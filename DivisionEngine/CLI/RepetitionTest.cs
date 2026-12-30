//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// `DivisionEngine.Editor.exe --cli repetitiontest [--cpu-only]` - checks the generic
// SDF domain repetition components (SDFBoxRepeat / SDFRotationalRepeat): component
// discovery, defaults, serialization, DTO packing and bounds, then deterministic
// renders for primitive and DSDF-instance repetition. `--cpu-only` runs the headless
// checks without creating a project or rendering.

using DivisionEngine.Components;
using DivisionEngine.Components.Lights;
using DivisionEngine.Components.SDFs;
using DivisionEngine.Components.SDFs.Domains;
using DivisionEngine.Components.SDFs.Effects;
using DivisionEngine.Components.SDFs.Primitives;
using DivisionEngine.Dsdf;
using DivisionEngine.Editor.Undo;
using DivisionEngine.MathUtilities;
using DivisionEngine.Projects;
using DivisionEngine.Projects.Assets;
using DivisionEngine.Projects.Scripting;
using DivisionEngine.Rendering;
using DivisionEngine.Serialization;
using DivisionEngine.Systems;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using EngineEnvironment = DivisionEngine.Components.Environment;
using Math = System.Math;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Headless checks for generic SDF domain repetition. The CPU half verifies the
    /// components are discoverable, serializable and packed into the DTO with the
    /// expected parameters and widened culling bounds. The render half proves the
    /// shader fold matches CPU-duplicated copies, covers infinite and limited box
    /// repetition, all rotational axes, and DSDF instances (including per-leaf materials
    /// resolved through the folded local point).
    /// </summary>
    internal static class RepetitionTest
    {
        private static int width = 320;
        private static int height = 180;
        private static string outDir = string.Empty;
        private static string testRoot = string.Empty;
        private static int passed;
        private static int failed;

        /// <summary>Runs the repetition checks.</summary>
        public static bool Run(string[] args)
        {
            width = GetInt(args, "--width", width);
            height = GetInt(args, "--height", height);
            outDir = GetString(args, "--out-dir", GetString(args, "--out",
                Path.Combine(System.Environment.CurrentDirectory, "artifacts", "repetition")));
            Directory.CreateDirectory(outDir);
            bool cpuOnly = HasFlag(args, "--cpu-only");
            Console.WriteLine("divisioncli repetitiontest: generic SDF domain repetition");

            try
            {
                RunCpuChecks();
                if (!cpuOnly)
                {
                    if (!Setup()) return Finish(false);
                    RunRenderChecks();
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"repetitiontest: {ex}");
                failed++;
            }
            finally
            {
                if (!cpuOnly) Teardown();
            }

            return Finish(failed == 0);
        }

        // ------------------------------------------------------------------ CPU checks

        private static void RunCpuChecks()
        {
            List<Type> componentTypes = ScriptAssemblyScope.GetComponentTypes();
            Check("SDFBoxRepeat is offered in the Add Component list",
                componentTypes.Contains(typeof(SDFBoxRepeat)));
            Check("SDFRotationalRepeat is offered in the Add Component list",
                componentTypes.Contains(typeof(SDFRotationalRepeat)));

            SDFBoxRepeat boxDefaults = new();
            Check("box repeat defaults to spacing 2 with unlimited limits",
                boxDefaults.spacing.x == 2f && boxDefaults.spacing.y == 2f && boxDefaults.spacing.z == 2f &&
                boxDefaults.limits.x == 0f && boxDefaults.limits.y == 0f && boxDefaults.limits.z == 0f);
            SDFRotationalRepeat rotDefaults = new();
            Check("rotational repeat defaults to 6 copies, radius 2 around Y",
                rotDefaults.count == 6 && rotDefaults.radius == 2f &&
                rotDefaults.axis == SDFRotationalRepeat.Axis.Y);

            SDFBoxRepeat box = new() { spacing = new float3(3f, 0f, 4f), limits = new float3(5f, 1f, 2f) };
            SDFBoxRepeat boxClone = (SDFBoxRepeat)box.Clone();
            boxClone.spacing = new float3(9f, 9f, 9f);
            boxClone.limits = new float3(9f, 9f, 9f);
            Check("box repeat Clone copies every field independently",
                box.spacing.x == 3f && box.spacing.z == 4f && box.limits.x == 5f &&
                boxClone.spacing.x == 9f && boxClone.limits.z == 9f);
            SDFRotationalRepeat rot = new() { count = 8, radius = 3.5f, axis = SDFRotationalRepeat.Axis.X };
            SDFRotationalRepeat rotClone = (SDFRotationalRepeat)rot.Clone();
            rotClone.count = 2;
            rotClone.radius = 9f;
            rotClone.axis = SDFRotationalRepeat.Axis.Z;
            Check("rotational repeat Clone copies every field independently",
                rot.count == 8 && rot.radius == 3.5f && rot.axis == SDFRotationalRepeat.Axis.X &&
                rotClone.count == 2 && rotClone.axis == SDFRotationalRepeat.Axis.Z);

            Dictionary<string, string> boxData = Serialize.Component(box);
            SDFBoxRepeat boxLoaded = new();
            Deserialize.SetComponentProperties(boxLoaded, boxData);
            Check("box repeat component round-trips through world serialization",
                boxLoaded.spacing.x == 3f && boxLoaded.spacing.y == 0f && boxLoaded.spacing.z == 4f &&
                boxLoaded.limits.x == 5f && boxLoaded.limits.y == 1f && boxLoaded.limits.z == 2f);
            Dictionary<string, string> rotData = Serialize.Component(rot);
            SDFRotationalRepeat rotLoaded = new();
            Deserialize.SetComponentProperties(rotLoaded, rotData);
            Check("rotational repeat component round-trips through world serialization",
                rotLoaded.count == 8 && rotLoaded.radius == 3.5f &&
                rotLoaded.axis == SDFRotationalRepeat.Axis.X);

            // DTO packing: none -> box uniform -> box limited -> scaled entity.
            World plainWorld = new("repeat-cpu-plain");
            uint plainSphere = AddSphere(plainWorld, new float3(0f, 0f, 0f), 1f);
            SDFObjectDTO plain = GetObject(plainWorld, 0);
            Check("a scene without a repeat component encodes mode 0 and base bounds",
                plain.repetitionParams.w == 0f && Near(plain.bounds.w, 1.06f));

            plainWorld.AddComponent(plainSphere, new SDFBoxRepeat
            {
                spacing = new float3(2f, 2f, 2f),
                limits = new float3(0f, 0f, 0f),
            });
            SDFObjectDTO uniform = GetObject(plainWorld, 0);
            Check("uniform box repeat encodes mode 1, spacing and an uncullable bound",
                uniform.repetitionParams.w == 1f && uniform.repetitionParams.x == 2f &&
                uniform.repetitionParams.y == 2f && uniform.repetitionParams.z == 2f &&
                uniform.repetitionLimits.x == 0f && uniform.repetitionLimits.y == 0f &&
                uniform.repetitionLimits.z == 0f && uniform.bounds.w >= 1e7f);
            Check("the pre-repetition radius is kept for the refraction interior step",
                Near(uniform.repetitionLimits.w, 1.06f));

            World limitedWorld = new("repeat-cpu-limited");
            uint limitedSphere = AddSphere(limitedWorld, new float3(0f, 0f, 0f), 1f);
            limitedWorld.AddComponent(limitedSphere, new SDFBoxRepeat
            {
                spacing = new float3(2f, 0f, 0f),
                limits = new float3(3f, 0f, 0f),
            });
            SDFObjectDTO limited = GetObject(limitedWorld, 0);
            Check("limited box repeat with 3 total cells spans 2 cells and widens bounds to 3.16",
                limited.repetitionParams.w == 1f && limited.repetitionLimits.x == 3f &&
                Near(limited.bounds.w, 3.16f, 0.02f) && Near(limited.bounds.x, 0f));

            World pairWorld = new("repeat-cpu-pair");
            uint pairSphere = AddSphere(pairWorld, new float3(0f, 0f, 0f), 1f);
            pairWorld.AddComponent(pairSphere, new SDFBoxRepeat
            {
                spacing = new float3(2f, 0f, 0f),
                limits = new float3(2f, 0f, 0f),
            });
            SDFObjectDTO pair = GetObject(pairWorld, 0);
            Check("limited box repeat with 2 total cells straddles the origin by half a cell",
                pair.repetitionLimits.x == 2f && Near(pair.bounds.w, 2.11f, 0.02f));

            World infiniteRowWorld = new("repeat-cpu-infinite-row");
            uint rowSphere = AddSphere(infiniteRowWorld, new float3(0f, 0f, 0f), 1f);
            infiniteRowWorld.AddComponent(rowSphere, new SDFBoxRepeat
            {
                spacing = new float3(2f, 0f, 0f),
                limits = new float3(0f, 1f, 1f),
            });
            SDFObjectDTO infiniteRow = GetObject(infiniteRowWorld, 0);
            Check("a zero limit on any repeated axis makes the bound uncullable",
                infiniteRow.repetitionParams.w == 1f && infiniteRow.bounds.w >= 1e7f);

            World identityWorld = new("repeat-cpu-identity");
            uint identitySphere = AddSphere(identityWorld, new float3(0f, 0f, 0f), 1f);
            identityWorld.AddComponent(identitySphere, new SDFBoxRepeat
            {
                spacing = new float3(2f, 2f, 2f),
                limits = new float3(1f, 1f, 1f),
            });
            SDFObjectDTO identity = GetObject(identityWorld, 0);
            Check("one copy per axis is the identity and leaves the shader path cold",
                identity.repetitionParams.w == 0f && Near(identity.bounds.w, 1.06f));

            World scaledWorld = new("repeat-cpu-scaled");
            uint scaledSphere = AddSphere(scaledWorld, new float3(5f, 1f, 2f), 1f);
            scaledWorld.GetComponent<Transform>(scaledSphere)!.scaling = new float3(2f, 2f, 2f);
            scaledWorld.AddComponent(scaledSphere, new SDFBoxRepeat
            {
                spacing = new float3(2f, 0f, 0f),
                limits = new float3(3f, 0f, 0f),
            });
            SDFObjectDTO scaled = GetObject(scaledWorld, 0);
            Check("repeated bounds follow the entity transform (position and scale)",
                Near(scaled.bounds.x, 5f) && Near(scaled.bounds.y, 1f) && Near(scaled.bounds.z, 2f) &&
                Near(scaled.bounds.w, 6.31f, 0.02f));

            // Rotational packing, all axes and identity.
            World rotWorld = new("repeat-cpu-rot");
            uint rotSphere = AddSphere(rotWorld, new float3(0f, 0f, 0f), 1f);
            rotWorld.AddComponent(rotSphere, new SDFRotationalRepeat
            {
                count = 6, radius = 2f, axis = SDFRotationalRepeat.Axis.Y,
            });
            SDFObjectDTO rotY = GetObject(rotWorld, 0);
            Check("rotational repeat encodes count, radius, axis and a widened bound",
                rotY.repetitionParams.w == 2f && rotY.repetitionParams.x == 6f &&
                rotY.repetitionParams.y == 2f && rotY.repetitionParams.z == 1f &&
                Near(rotY.bounds.w, 3.16f, 0.02f) && Near(rotY.repetitionLimits.w, 1.06f));

            rotWorld.GetComponent<SDFRotationalRepeat>(rotSphere)!.axis = SDFRotationalRepeat.Axis.X;
            rotWorld.GetComponent<SDFRotationalRepeat>(rotSphere)!.count = 4;
            rotWorld.GetComponent<SDFRotationalRepeat>(rotSphere)!.radius = 3f;
            SDFObjectDTO rotX = GetObject(rotWorld, 0);
            Check("rotational repeat around X encodes axis 0 and widens bounds",
                rotX.repetitionParams.w == 2f && rotX.repetitionParams.z == 0f &&
                Near(rotX.bounds.w, 4.21f, 0.02f));
            rotWorld.GetComponent<SDFRotationalRepeat>(rotSphere)!.axis = SDFRotationalRepeat.Axis.Z;
            SDFObjectDTO rotZ = GetObject(rotWorld, 0);
            Check("rotational repeat around Z encodes axis 2",
                rotZ.repetitionParams.w == 2f && rotZ.repetitionParams.z == 2f);

            rotWorld.GetComponent<SDFRotationalRepeat>(rotSphere)!.count = 0;
            rotWorld.GetComponent<SDFRotationalRepeat>(rotSphere)!.radius = 0f;
            SDFObjectDTO rotIdentity = GetObject(rotWorld, 0);
            Check("a single zero-radius rotation is the identity",
                rotIdentity.repetitionParams.w == 0f && Near(rotIdentity.bounds.w, 1.06f));

            // Precedence and no-op spacing.
            World bothWorld = new("repeat-cpu-both");
            uint bothSphere = AddSphere(bothWorld, new float3(0f, 0f, 0f), 1f);
            bothWorld.AddComponent(bothSphere, new SDFBoxRepeat
            {
                spacing = new float3(3f, 0f, 0f),
                limits = new float3(3f, 0f, 0f),
            });
            bothWorld.AddComponent(bothSphere, new SDFRotationalRepeat
            {
                count = 6, radius = 2f, axis = SDFRotationalRepeat.Axis.Y,
            });
            SDFObjectDTO both = GetObject(bothWorld, 0);
            Check("box repetition wins when both components are on one entity",
                both.repetitionParams.w == 1f && both.repetitionParams.x == 3f &&
                Near(both.bounds.w, 4.21f, 0.02f));

            World zeroSpacingWorld = new("repeat-cpu-zero-spacing");
            uint zeroSphere = AddSphere(zeroSpacingWorld, new float3(0f, 0f, 0f), 1f);
            zeroSpacingWorld.AddComponent(zeroSphere, new SDFBoxRepeat
            {
                spacing = new float3(0f, 0f, 0f),
                limits = new float3(3f, 3f, 3f),
            });
            SDFObjectDTO zeroSpacing = GetObject(zeroSpacingWorld, 0);
            Check("zero spacing disables box repetition",
                zeroSpacing.repetitionParams.w == 0f && Near(zeroSpacing.bounds.w, 1.06f));

            World planeWorld = new("repeat-cpu-plane");
            uint plane = planeWorld.CreateEntity("plane");
            planeWorld.AddComponent(plane, new Transform());
            planeWorld.AddComponent(plane, new SDFPlane());
            planeWorld.AddComponent(plane, new SDFBoxRepeat());
            SDFObjectDTO planeDto = GetObject(planeWorld, 5);
            Check("an infinite plane is not repeated",
                planeDto.repetitionParams.w == 0f);
        }

        private static uint AddSphere(World world, float3 position, float radius)
        {
            uint entity = world.CreateEntity("sphere");
            world.AddComponent(entity, new Transform { position = position });
            world.AddComponent(entity, new SDFSphere { radius = radius });
            return entity;
        }

        private static SDFObjectDTO GetObject(World world, int type)
        {
            (_, SDFObjectDTO[] objects, _) = SDFRenderSystem.GetFullWorldSDFData(world);
            foreach (SDFObjectDTO obj in objects)
                if (obj.type == type) return obj;
            throw new InvalidOperationException($"No object of type {type} in '{world.Name}'.");
        }

        // ------------------------------------------------------------------ render checks

        private static void RunRenderChecks()
        {
            testRoot = Path.Combine(Path.GetTempPath(), $"DivisionEngineRepetitionTest_{Guid.NewGuid():N}");
            if (!Setup()) return;

            // A two-material fixture: red sphere at x = -0.6, blue sphere at x = +0.6.
            // It is a certified exact union with two leaves, so the no-repeat DTO carries
            // leaf bounds and exact flags while the repeated DTO must drop them.
            DsdfDocument doc = new();
            doc.Metadata.Name = "Repeat Fixture";
            doc.Bounds = new DsdfBounds(new float3(-1.15f, -0.5f, -0.5f), new float3(1.15f, 0.5f, 0.5f));
            doc.Materials.Add(new DsdfMaterial
            {
                Name = "red", BaseColor = new float4(0.85f, 0.10f, 0.06f, 1f),
                Roughness = 0.85f, Metallic = 0f, Specular = 0f,
            });
            doc.Materials.Add(new DsdfMaterial
            {
                Name = "blue", BaseColor = new float4(0.05f, 0.18f, 0.90f, 1f),
                Roughness = 0.85f, Metallic = 0f, Specular = 0f,
            });
            int sphereA = doc.Emit(DsdfOpcode.Sphere, [0.45f]);
            int moveA = doc.Emit(DsdfOpcode.Translate, [-0.6f, 0f, 0f], [sphereA]);
            int paintA = doc.Emit(DsdfOpcode.SetMaterial, [0f], [moveA]);
            int sphereB = doc.Emit(DsdfOpcode.Sphere, [0.45f]);
            int moveB = doc.Emit(DsdfOpcode.Translate, [0.6f, 0f, 0f], [sphereB]);
            int paintB = doc.Emit(DsdfOpcode.SetMaterial, [1f], [moveB]);
            doc.Root = doc.Emit(DsdfOpcode.Union, [], [paintA, paintB]);
            string fixturePath = Path.Combine(testRoot, "repeat-fixture.dsdf");
            File.WriteAllText(fixturePath, DsdfWriter.WriteJson(doc));
            string modelsFolder = Path.Combine(ProjectManager.CurrentProjectPath!, "Assets", "Models");
            Directory.CreateDirectory(modelsFolder);
            DsdfAssetImportResult import = DsdfAssetImport.ImportFileAsync(fixturePath, modelsFolder)
                .GetAwaiter().GetResult();
            Check("the two-material repetition fixture imports", import.Success);
            if (!import.Success)
            {
                Console.Error.WriteLine($"repetitiontest: fixture import failed: {import.Error}");
                return;
            }
            AssetMetadata? metadata = AssetDatabase.GetAssetMetadataByPath(
                Path.Combine("Assets", "Models", "repeat-fixture.dsdf"));
            if (metadata == null)
            {
                Check("the repetition fixture has asset metadata", false);
                return;
            }
            DSDFAsset? fixtureAsset = ProjectManager.AssetManager!
                .LoadAssetAsync<DSDFAsset>(metadata.ID).GetAwaiter().GetResult();
            Check("the repetition fixture loads its document",
                fixtureAsset?.Document != null && fixtureAsset.Document.Nodes.Count > 0);
            if (fixtureAsset?.Document == null) return;

            World world = BuildScene();
            WorldManager.SetWorld(world);
            WorldManager.SwitchWorld(world.Name);
            UndoManager.Clear();
            RenderPipeline pipeline = new();
            if (!pipeline.BindCurrentWorld())
                throw new InvalidOperationException("the repetition scene did not bind to the renderer.");

            float4[] empty = [.. Render(pipeline)];
            WritePng(empty, Path.Combine(outDir, "baseline.png"));

            RunBoxRenderChecks(world, pipeline, empty);
            RunRotationalRenderChecks(world, pipeline, empty);
            RunDsdfRenderChecks(world, pipeline, metadata.ID);
        }

        private static void RunBoxRenderChecks(World world, RenderPipeline pipeline, float4[] empty)
        {
            // Limited row: 3 copies along X at -3, 0 and +3. Compare against three
            // ordinary sphere entities at the same positions; no shadows or AO so the
            // two scenes differ only by the fold and the normal estimator.
            uint sphere = AddRenderSphere(world, new float3(0f, 1f, 0f), 0.6f,
                new float4(0.82f, 0.52f, 0.16f, 1f));
            float4[] single = [.. Render(pipeline)];
            WritePng(single, Path.Combine(outDir, "box-single.png"));
            Check("the single sphere renders before repetition is added",
                CountChanged(empty, single) > width * height / 200);

            SDFBoxRepeat limited = new()
            {
                spacing = new float3(3f, 0f, 0f),
                limits = new float3(3f, 0f, 0f),
            };
            world.AddComponent(sphere, limited);
            SDFObjectDTO limitedDto = GetObject(world, 0);
            Check("limited box repeat DTO has mode 1, 3 copies and a finite widened bound",
                limitedDto.repetitionParams.w == 1f && limitedDto.repetitionLimits.x == 3f &&
                limitedDto.bounds.w > 1.5f && limitedDto.bounds.w < 1e7f);
            float4[] repeated = [.. Render(pipeline)];
            WritePng(repeated, Path.Combine(outDir, "box-limited.png"));
            int limitedChanged = CountChanged(single, repeated);
            Check("limited box repetition adds copies outside the base sphere bound",
                limitedChanged > width * height / 100);
            Console.WriteLine($"    limited box: {limitedChanged} pixels changed");

            world.RemoveComponent<SDFBoxRepeat>(sphere);
            world.DestroyEntity(sphere);
            uint[] copies =
            [
                AddRenderSphere(world, new float3(-3f, 1f, 0f), 0.6f, new float4(0.82f, 0.52f, 0.16f, 1f)),
                AddRenderSphere(world, new float3(0f, 1f, 0f), 0.6f, new float4(0.82f, 0.52f, 0.16f, 1f)),
                AddRenderSphere(world, new float3(3f, 1f, 0f), 0.6f, new float4(0.82f, 0.52f, 0.16f, 1f)),
            ];
            float4[] duplicated = [.. Render(pipeline)];
            WritePng(duplicated, Path.Combine(outDir, "box-limited-copies.png"));
            (float mean, float max, int over) = CompareFrames(repeated, duplicated);
            Console.WriteLine($"    limited box vs CPU copies: mean={mean:F4} max={max:F4} over0.05={over}");
            Check("limited box repetition matches CPU-duplicated copies",
                mean < 0.01f && over < width * height / 100);
            foreach (uint copy in copies) world.DestroyEntity(copy);

            // Even count: two copies straddle the origin at x = -1.5 and +1.5.
            uint evenSphere = AddRenderSphere(world, new float3(0f, 1f, 0f), 0.5f,
                new float4(0.72f, 0.30f, 0.62f, 1f));
            world.AddComponent(evenSphere, new SDFBoxRepeat
            {
                spacing = new float3(3f, 0f, 0f),
                limits = new float3(2f, 0f, 0f),
            });
            SDFObjectDTO evenDto = GetObject(world, 0);
            Check("even box count has finite bounds",
                evenDto.repetitionLimits.x == 2f && Near(evenDto.bounds.w, 2.11f, 0.02f));
            float4[] evenRepeated = [.. Render(pipeline)];
            WritePng(evenRepeated, Path.Combine(outDir, "box-limited-even.png"));
            world.DestroyEntity(evenSphere);
            uint evenLeft = AddRenderSphere(world, new float3(-1.5f, 1f, 0f), 0.5f,
                new float4(0.72f, 0.30f, 0.62f, 1f));
            uint evenRight = AddRenderSphere(world, new float3(1.5f, 1f, 0f), 0.5f,
                new float4(0.72f, 0.30f, 0.62f, 1f));
            float4[] evenCopies = [.. Render(pipeline)];
            world.DestroyEntity(evenLeft);
            world.DestroyEntity(evenRight);
            (mean, max, over) = CompareFrames(evenRepeated, evenCopies);
            Console.WriteLine($"    even box (2 copies) vs CPU copies: mean={mean:F4} max={max:F4} over0.05={over}");
            Check("even box count matches two CPU copies straddling the origin",
                mean < 0.01f && over < width * height / 100);

            // Infinite row: compare the central crop against an 11-cell finite row.
            uint row = AddRenderSphere(world, new float3(0f, 1f, 0f), 0.3f,
                new float4(0.25f, 0.72f, 0.32f, 1f));
            SDFBoxRepeat rowRepeat = new()
            {
                spacing = new float3(2f, 0f, 0f),
                limits = new float3(0f, 0f, 0f),
            };
            world.AddComponent(row, rowRepeat);
            SDFObjectDTO rowDto = GetObject(world, 0);
            Check("infinite row repetition keeps an uncullable bound",
                rowDto.repetitionParams.w == 1f && rowDto.bounds.w >= 1e7f);
            float4[] infiniteRow = [.. Render(pipeline)];
            WritePng(infiniteRow, Path.Combine(outDir, "box-infinite-row.png"));
            rowRepeat.limits = new float3(11f, 0f, 0f);
            float4[] finiteRow = [.. Render(pipeline)];
            WritePng(finiteRow, Path.Combine(outDir, "box-finite-row.png"));
            (mean, max, over) = CompareFrames(infiniteRow, finiteRow, width / 4, 3 * width / 4);
            Console.WriteLine($"    infinite vs 11-cell finite row (centre): mean={mean:F4} max={max:F4} over0.05={over}");
            Check("infinite row repetition matches the finite grid across its visible centre",
                mean < 0.01f && over < width * height / 200);
            world.DestroyEntity(row);

            // Infinite 3D grid: verify it renders and produces finite pixels.
            uint grid = AddRenderSphere(world, new float3(0.4f, 0.9f, 0.5f), 0.22f,
                new float4(0.28f, 0.42f, 0.86f, 1f));
            world.AddComponent(grid, new SDFBoxRepeat
            {
                spacing = new float3(2f, 2f, 2f),
                limits = new float3(0f, 0f, 0f),
            });
            float4[] gridFrame = [.. Render(pipeline)];
            WritePng(gridFrame, Path.Combine(outDir, "box-infinite-grid.png"));
            int gridChanged = CountChanged(empty, gridFrame);
            Console.WriteLine($"    infinite 3D grid: {gridChanged} pixels changed");
            Check("infinite 3D box repetition renders a visible grid",
                gridChanged > width * height / 20);
            Check("the infinite grid frame is finite", AllFinite(gridFrame));
            world.DestroyEntity(grid);
        }

        private static void RunRotationalRenderChecks(World world, RenderPipeline pipeline, float4[] empty)
        {
            const float radius = 2f;
            const int count = 6;
            float4 color = new(0.58f, 0.34f, 0.82f, 1f);

            // Y axis: ring in XZ at y = 1.2.
            uint ringY = AddRenderSphere(world, new float3(0f, 1.2f, 0f), 0.35f, color);
            world.AddComponent(ringY, new SDFRotationalRepeat
            {
                count = count, radius = radius, axis = SDFRotationalRepeat.Axis.Y,
            });
            SDFObjectDTO rotDto = GetObject(world, 0);
            Check("rotational Y DTO has mode 2, count 6, radius 2, axis 1 and widened bounds",
                rotDto.repetitionParams.w == 2f && rotDto.repetitionParams.x == 6f &&
                rotDto.repetitionParams.y == 2f && rotDto.repetitionParams.z == 1f &&
                rotDto.bounds.w > 1.5f && rotDto.bounds.w < 1e7f);
            float4[] rotY = [.. Render(pipeline)];
            WritePng(rotY, Path.Combine(outDir, "rot-y.png"));
            Check("rotational Y repetition renders copies",
                CountChanged(empty, rotY) > width * height / 100);
            world.DestroyEntity(ringY);

            List<uint> ringYCopies = [];
            for (int k = 0; k < count; k++)
            {
                float a = k * MathF.PI * 2f / count;
                ringYCopies.Add(AddRenderSphere(world,
                    new float3(radius * MathF.Cos(a), 1.2f, radius * MathF.Sin(a)), 0.35f, color));
            }
            float4[] rotYCopies = [.. Render(pipeline)];
            WritePng(rotYCopies, Path.Combine(outDir, "rot-y-copies.png"));
            (float mean, float max, int over) = CompareFrames(rotY, rotYCopies);
            Console.WriteLine($"    rotational Y vs CPU copies: mean={mean:F4} max={max:F4} over0.05={over}");
            Check("rotational Y repetition matches CPU-duplicated copies",
                mean < 0.01f && over < width * height / 100);
            foreach (uint copy in ringYCopies) world.DestroyEntity(copy);

            // X axis: ring in YZ around (0, 1.2, 0).
            uint ringX = AddRenderSphere(world, new float3(0f, 1.2f, 0f), 0.3f, color);
            world.AddComponent(ringX, new SDFRotationalRepeat
            {
                count = count, radius = radius, axis = SDFRotationalRepeat.Axis.X,
            });
            SDFObjectDTO rotXDto = GetObject(world, 0);
            Check("rotational X DTO encodes axis 0",
                rotXDto.repetitionParams.w == 2f && rotXDto.repetitionParams.z == 0f);
            float4[] rotX = [.. Render(pipeline)];
            WritePng(rotX, Path.Combine(outDir, "rot-x.png"));
            world.DestroyEntity(ringX);

            List<uint> ringXCopies = [];
            for (int k = 0; k < count; k++)
            {
                float a = k * MathF.PI * 2f / count;
                ringXCopies.Add(AddRenderSphere(world,
                    new float3(0f, 1.2f + radius * MathF.Cos(a), radius * MathF.Sin(a)), 0.3f, color));
            }
            float4[] rotXCopies = [.. Render(pipeline)];
            WritePng(rotXCopies, Path.Combine(outDir, "rot-x-copies.png"));
            (mean, max, over) = CompareFrames(rotX, rotXCopies);
            Console.WriteLine($"    rotational X vs CPU copies: mean={mean:F4} max={max:F4} over0.05={over}");
            Check("rotational X repetition matches CPU-duplicated copies",
                mean < 0.01f && over < width * height / 100);
            foreach (uint copy in ringXCopies) world.DestroyEntity(copy);

            // Z axis: ring in XY around (0, 1.2, 0).
            uint ringZ = AddRenderSphere(world, new float3(0f, 1.2f, 0f), 0.3f, color);
            world.AddComponent(ringZ, new SDFRotationalRepeat
            {
                count = count, radius = radius, axis = SDFRotationalRepeat.Axis.Z,
            });
            SDFObjectDTO rotZDto = GetObject(world, 0);
            Check("rotational Z DTO encodes axis 2",
                rotZDto.repetitionParams.w == 2f && rotZDto.repetitionParams.z == 2f);
            float4[] rotZ = [.. Render(pipeline)];
            WritePng(rotZ, Path.Combine(outDir, "rot-z.png"));
            world.DestroyEntity(ringZ);

            List<uint> ringZCopies = [];
            for (int k = 0; k < count; k++)
            {
                float a = k * MathF.PI * 2f / count;
                ringZCopies.Add(AddRenderSphere(world,
                    new float3(radius * MathF.Cos(a), 1.2f + radius * MathF.Sin(a), 0f), 0.3f, color));
            }
            float4[] rotZCopies = [.. Render(pipeline)];
            WritePng(rotZCopies, Path.Combine(outDir, "rot-z-copies.png"));
            (mean, max, over) = CompareFrames(rotZ, rotZCopies);
            Console.WriteLine($"    rotational Z vs CPU copies: mean={mean:F4} max={max:F4} over0.05={over}");
            Check("rotational Z repetition matches CPU-duplicated copies",
                mean < 0.01f && over < width * height / 100);
            foreach (uint copy in ringZCopies) world.DestroyEntity(copy);
        }

        private static void RunDsdfRenderChecks(World world, RenderPipeline pipeline, string assetId)
        {
            uint entity = DSDFInstancing.InstantiateAsync(assetId, world, new float3(0f, 1f, 0f))
                .GetAwaiter().GetResult();
            Check("the DSDF fixture instantiates", entity != uint.MaxValue &&
                world.GetComponent<DSDFInstance>(entity) != null);
            if (entity == uint.MaxValue) return;

            SDFObjectDTO before = GetObject(world, 16);
            Check("the unrepeated DSDF fixture is certified with leaf bounds",
                before.repetitionParams.w == 0f && before.dsdfLeafBoundCount > 0 &&
                ((int)before.parameters.x & DsdfCertification.ExactUnionFlag) != 0);
            float4[] single = [.. Render(pipeline)];
            WritePng(single, Path.Combine(outDir, "dsdf-single.png"));
            Check("the DSDF fixture renders", CountChanged(new float4[width * height], single) > 0);
            (int redCentre, int blueCentre) = CountMaterialHues(single, width / 3, 2 * width / 3);
            Console.WriteLine($"    DSDF single: red={redCentre} blue={blueCentre}");
            Check("both fixture materials render on the base copy", redCentre > 20 && blueCentre > 20);

            world.AddComponent(entity, new SDFBoxRepeat
            {
                spacing = new float3(4f, 0f, 0f),
                limits = new float3(3f, 0f, 0f),
            });
            SDFObjectDTO after = GetObject(world, 16);
            Console.WriteLine($"    DSDF after: mode={after.repetitionParams.w} " +
                $"params=({after.repetitionParams.x},{after.repetitionParams.y},{after.repetitionParams.z}) " +
                $"flags={(int)after.parameters.x} leafCount={after.dsdfLeafBoundCount} " +
                $"subCount={after.dsdfSubBoundCount} bounds={after.bounds.w:F2} component={world.GetComponent<SDFBoxRepeat>(entity) != null}");
            Check("repeated DSDF DTO drops certification, leaf masks and sub-bounds",
                after.repetitionParams.w == 1f && ((int)after.parameters.x) == 0 &&
                after.dsdfLeafBoundCount == 0 && after.dsdfSubBoundCount == 0);
            Check("repeated DSDF DTO widens the culling bound",
                after.bounds.w > before.bounds.w * 1.5f && after.bounds.w < 1e7f);

            float4[] repeated = [.. Render(pipeline)];
            WritePng(repeated, Path.Combine(outDir, "dsdf-repeat.png"));
            int changed = CountChanged(single, repeated);
            int leftChanged = CountChangedInColumns(single, repeated, 0, width / 3);
            int rightChanged = CountChangedInColumns(single, repeated, 2 * width / 3, width);
            (int redLeft, int blueLeft) = CountMaterialHues(repeated, 0, width / 3);
            (int redRight, int blueRight) = CountMaterialHues(repeated, 2 * width / 3, width);
            Console.WriteLine($"    DSDF repeat: changed={changed} left={leftChanged} right={rightChanged} " +
                $"leftRed={redLeft} leftBlue={blueLeft} rightRed={redRight} rightBlue={blueRight}");
            Check("DSDF box repetition renders copies in both side thirds",
                leftChanged > 40 && rightChanged > 40);
            Check("per-leaf materials resolve correctly on the repeated side copies",
                redLeft > 10 && blueLeft > 10 && redRight > 10 && blueRight > 10);
            Check("the repeated DSDF frame is finite", AllFinite(repeated));
        }

        // ------------------------------------------------------------------ scene + helpers

        private static bool Setup()
        {
            testRoot = Path.Combine(Path.GetTempPath(), $"DivisionEngineRepetitionTest_{Guid.NewGuid():N}");
            Directory.CreateDirectory(testRoot);
            WorldManager.ClearAllWorlds();
            WorldManager.EnsureDefaultWorld();
            ScriptCompilationPipeline.SetCompiler(new RoslynScriptCompiler());
            if (!ProjectManager.SaveNewProject("RepetitionTest", Path.Combine(testRoot, "Project")))
                return false;
            if (!WaitForScriptsToLoad()) return false;
            AssetDatabase.StopFileWatcher();
            return true;
        }

        private static void Teardown()
        {
            try
            {
                if (ProjectManager.IsCurrentLoaded) ProjectManager.CloseProject();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"repetitiontest: cleanup failed: {ex.Message}");
            }
            UndoManager.Clear();
            WorldManager.ClearAllWorlds();
            if (testRoot.Length == 0) return;
            try { Directory.Delete(testRoot, recursive: true); }
            catch (Exception ex) { Console.Error.WriteLine($"repetitiontest: could not delete temp files: {ex.Message}"); }
        }

        private static bool WaitForScriptsToLoad()
        {
            if (ScriptCompilationPipeline.CurrentLoadContext != null) return true;
            using ManualResetEventSlim loaded = new(false);
            void OnScriptsLoaded(ScriptLoadContext context) => loaded.Set();
            ScriptCompilationPipeline.ScriptsLoaded += OnScriptsLoaded;
            try { return loaded.Wait(TimeSpan.FromMinutes(2)); }
            finally { ScriptCompilationPipeline.ScriptsLoaded -= OnScriptsLoaded; }
        }

        private static World BuildScene()
        {
            World world = new("repetition-preview");
            uint environment = world.CreateEntity("Environment");
            world.AddComponent(environment, new EngineEnvironment
            {
                skyType = EngineEnvironment.SkyType.Gradient,
                bottomSkyColor = new float4(0.10f, 0.11f, 0.14f, 1f),
                middleSkyColor = new float4(0.32f, 0.40f, 0.52f, 1f),
                topSkyColor = new float4(0.16f, 0.28f, 0.52f, 1f),
                skyIntensity = 1f,
                ambientStrength = 0.22f,
            });
            uint sun = world.CreateEntity("Sun");
            world.AddComponent(sun, new Transform
            {
                rotation = new float3(45f * MathUtilities.Math.Deg2Rad,
                    -35f * MathUtilities.Math.Deg2Rad, 0f).EulerToQuaternion(),
            });
            world.AddComponent(sun, new DirectionalLight
            {
                color = new float4(1f, 0.97f, 0.92f, 1f),
                intensity = 1.6f,
            });
            uint ground = world.CreateEntity("Ground");
            world.AddComponent(ground, new Transform { position = new float3(0f, -0.5f, 0f) });
            world.AddComponent(ground, new SDFBox { size = new float3(40f, 0.5f, 40f) });
            world.AddComponent(ground, Matte(new float4(0.34f, 0.36f, 0.38f, 1f)));
            world.AddComponent(ground, NoShadows());

            float3 cameraPosition = new(0f, 3.2f, 10f);
            float3 cameraTarget = new(0f, 1.5f, 0f);
            float3 look = (cameraTarget - cameraPosition).Normalize();
            uint camera = world.CreateEntity("Camera");
            world.AddComponent(camera, new Transform
            {
                position = cameraPosition,
                rotation = new float3(MathF.Asin(Math.Clamp(look.y, -1f, 1f)),
                    MathF.Atan2(-look.x, -look.z), 0f).EulerToQuaternion().Normalize(),
            });
            world.AddComponent(camera, new Camera
            {
                fieldOfView = 45f,
                isActive = true,
                antiAliasing = Camera.AntiAliasingMode.None,
                enableDenoise = false,
                maxRaySteps = 192,
                maxShadowRaySteps = 160,
            });
            world.AddComponent(camera, new PostProcessing { enableAcesTonemapper = false });
            return world;
        }

        private static uint AddRenderSphere(World world, float3 position, float radius, float4 color)
        {
            uint entity = AddSphere(world, position, radius);
            world.AddComponent(entity, Matte(color));
            world.AddComponent(entity, NoShadows());
            return entity;
        }

        private static SDFMaterial Matte(float4 color) => new()
        {
            albedoColor = color,
            roughness = 0.85f,
            metallic = 0f,
            specular = 0f,
            reflectance = 0f,
            ambientOcclusion = 0f,
            ambientRange = 1f,
            ambientFalloff = 2f,
        };

        private static Shadows NoShadows() => new()
        {
            shadowStyle = Shadows.ShadowType.Soft,
            shadowCaster = false,
            shadowReceiver = false,
            penumbraDistance = 2f,
        };

        private static float4[] Render(RenderPipeline pipeline)
        {
            RenderPipeline.DeterministicCapture = true;
            MathUtilities.Random.Seed(12345);
            return pipeline.RenderFixedFrames(width, height, 1, 1.0 / 60.0)
                   ?? throw new InvalidOperationException("Render produced no pixels.");
        }

        private static (float Mean, float Max, int Over) CompareFrames(float4[] a, float4[] b,
            int x0 = 0, int x1 = -1, int y0 = 0, int y1 = -1)
        {
            if (x1 < 0) x1 = width;
            if (y1 < 0) y1 = height;
            double sum = 0;
            float max = 0f;
            int over = 0;
            int count = 0;
            for (int y = y0; y < y1; y++)
            {
                for (int x = x0; x < x1; x++)
                {
                    int index = y * width + x;
                    float d = MathF.Abs(a[index].x - b[index].x) +
                              MathF.Abs(a[index].y - b[index].y) +
                              MathF.Abs(a[index].z - b[index].z);
                    sum += d;
                    if (d > max) max = d;
                    if (d > 0.05f) over++;
                    count++;
                }
            }
            return (count > 0 ? (float)(sum / count) : 0f, max, over);
        }

        private static int CountChanged(float4[] a, float4[] b)
        {
            int changed = 0;
            for (int i = 0; i < a.Length && i < b.Length; i++)
            {
                float d = MathF.Abs(a[i].x - b[i].x) + MathF.Abs(a[i].y - b[i].y) +
                          MathF.Abs(a[i].z - b[i].z);
                if (d > 0.05f) changed++;
            }
            return changed;
        }

        private static int CountChangedInColumns(float4[] a, float4[] b, int x0, int x1)
        {
            int changed = 0;
            for (int y = 0; y < height; y++)
            {
                for (int x = x0; x < x1; x++)
                {
                    int i = y * width + x;
                    float d = MathF.Abs(a[i].x - b[i].x) + MathF.Abs(a[i].y - b[i].y) +
                              MathF.Abs(a[i].z - b[i].z);
                    if (d > 0.05f) changed++;
                }
            }
            return changed;
        }

        private static (int Red, int Blue) CountMaterialHues(float4[] pixels, int x0, int x1)
        {
            int red = 0;
            int blue = 0;
            for (int y = 0; y < height; y++)
            {
                for (int x = x0; x < x1; x++)
                {
                    float4 p = pixels[y * width + x];
                    if (p.x > 0.16f && p.x > p.y * 1.5f && p.x > p.z * 1.5f) red++;
                    if (p.z > 0.18f && p.z > p.x * 1.6f && p.z > p.y * 1.6f) blue++;
                }
            }
            return (red, blue);
        }

        private static bool AllFinite(float4[] pixels)
        {
            foreach (float4 p in pixels)
                if (!float.IsFinite(p.x) || !float.IsFinite(p.y) || !float.IsFinite(p.z)) return false;
            return true;
        }

        private static bool Near(float actual, float expected, float tolerance = 1e-3f) =>
            MathF.Abs(actual - expected) <= tolerance;

        private static void Check(string name, bool condition)
        {
            Console.WriteLine(condition ? $"  PASS  {name}" : $"  FAIL  {name}");
            if (condition) passed++; else failed++;
        }

        private static bool Finish(bool ok)
        {
            Console.WriteLine($"repetitiontest: {passed} passed, {failed} failed");
            DivisionCLI.SetExitCode(ok && failed == 0 ? 0 : 1);
            return true;
        }

        private static bool HasFlag(string[] args, string name) => Array.IndexOf(args, name) >= 0;

        private static string GetString(string[] args, string name, string fallback)
        {
            int index = Array.IndexOf(args, name);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : fallback;
        }

        private static int GetInt(string[] args, string name, int fallback)
        {
            int index = Array.IndexOf(args, name);
            if (index >= 0 && index + 1 < args.Length &&
                int.TryParse(args[index + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
                return value;
            return fallback;
        }

        private static void WritePng(float4[] pixels, string path)
        {
            using SKBitmap bitmap = new(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque));
            byte[] bytes = new byte[width * height * 4];
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    float4 pixel = pixels[(height - 1 - y) * width + x];
                    int index = (y * width + x) * 4;
                    bytes[index + 0] = ToByte(pixel.x);
                    bytes[index + 1] = ToByte(pixel.y);
                    bytes[index + 2] = ToByte(pixel.z);
                    bytes[index + 3] = 255;
                }
            }
            Marshal.Copy(bytes, 0, bitmap.GetPixels(), bytes.Length);
            using SKImage image = SKImage.FromBitmap(bitmap);
            using SKData data = image.Encode(SKEncodedImageFormat.Png, 90);
            using FileStream stream = File.Create(path);
            data.SaveTo(stream);
        }

        private static byte ToByte(float value) =>
            (byte)Math.Clamp((int)(Math.Clamp(value, 0f, 1f) * 255f), 0, 255);
    }
}
