//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Components;
using DivisionEngine.Components.SDFs;
using DivisionEngine.Components.SDFs.Domains;
using DivisionEngine.Editor.Systems;
using DivisionEngine.Editor.Undo;
using DivisionEngine.Input;
using DivisionEngine.Projects.Assets;
using DivisionEngine.Projects.Scripting;
using DivisionEngine.Serialization;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Threading;
using static DivisionEngine.Editor.CliChecks;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Headless regression checks for engine behaviour that has no visible surface.
    /// Invoked as <c>DivisionEngine.Editor.exe --cli selftest</c>.
    /// </summary>
    /// <remarks>
    /// These cover the fixes that are easy to regress and cheap to verify without a GPU or a
    /// window: locale-independent serialization, matrix accessors, world snapshots, undo
    /// trimming/coalescing, the play-mode single-step gate, editor camera input while paused,
    /// and terrain noise range.
    /// </remarks>
    internal static class EngineSelfTest
    {

        internal static bool Run()
        {
            CliChecks.Reset();

            Console.WriteLine("Division Engine self test");

            // Runs first: nothing has touched the editor selection yet.
            Check("Selection defaults to no entity", () => Selection.Entity == uint.MaxValue);
            Check("Selection defaults to SelectionType.None", () => Selection.SelectedType == SelectionType.None);

            Check("Play mode can be single-stepped while paused", CheckStepWhilePaused);
            Check("Editor camera applies a mouse delta once while paused", CheckPausedEditorCameraLook);

            Check("Vector serialization is culture independent", CheckCultureRoundTrip);
            Check("Retired terrain interpolation fields are ignored", CheckTerrainInterpolationFieldRetired);
            Check("Matrix accessors write through", CheckMatrixAccessors);
            Check("World snapshot preserves entity ids", CheckSnapshotIds);
            Check("World snapshot leaves the live editor camera alone", CheckSnapshotEditorCamera);
            Check("Restore keeps entity ids stable", CheckRestoreIds);
            Check("Undo keeps the newest commands on top", CheckUndoTrimming);
            Check("Undo coalesces repeated edits of one field", CheckUndoCoalescing);
            Check("Terrain noise spans a usable range", CheckTerrainNoise);
            Check("Asset types: .cs/.hlsl/.sdfLib", CheckAssetTypes);
            Check("SDF domain repetition components discover and round-trip",
                CheckRepetitionComponents);
            Check("World queries survive mutation while enumerating", CheckQuerySnapshot);
            Check("Log list is safe under concurrent writes", CheckLogConcurrency);
            Check("CLI args accept --flag=value, case-insensitive names and repeated values", CheckCliArgsParsing);
            Check("CLI args reject missing values and invalid numbers", CheckCliArgsErrors);
            Check("CLI args reject unknown options while accepting render-command flags", CheckCliArgsValidation);

            Console.WriteLine();
            Console.WriteLine(CliChecks.Json(includeSkipped: true));
            Console.WriteLine(CliChecks.Failed == 0 ? "selftest: PASS" : "selftest: FAIL");

            DivisionCLI.SetExitCode(CliChecks.Failed == 0 ? 0 : 1);
            return true;
        }


        /// <summary>
        /// RunFrame must refuse to advance while paused unless the caller explicitly steps.
        /// </summary>
        private static bool CheckStepWhilePaused()
        {
            bool wasRunning = EngineCore.IsRunning;
            try
            {
                EngineCore.Start();
                EngineCore.Pause();

                bool blocked = EngineCore.RunFrame();
                bool stepped = EngineCore.RunFrame(step: true);

                // With no world bound both paths are null-safe, so this isolates the paused gate.
                return !blocked && stepped;
            }
            finally
            {
                EngineCore.Stop();
                if (wasRunning) EngineCore.Start();
            }
        }

        /// <summary>
        /// A paused play session skips the play loop, so nothing clears the per-frame mouse
        /// deltas there. The editor camera still drives the viewport in that state, and it used
        /// to re-apply the same accumulated delta on every editor frame - spinning the view away.
        /// </summary>
        private static bool CheckPausedEditorCameraLook()
        {
            World? previousWorld = WorldManager.CurrentWorld;
            World world = new("selftest_paused_camera");

            world.AddEntityWithId(EditorCamera.EditorCameraId);
            world.AddComponent(EditorCamera.EditorCameraId, new Transform { position = new float3(0, 2, 7) });
            world.AddComponent(EditorCamera.EditorCameraId, new Camera { isActive = true });
            world.AddComponent(EditorCamera.EditorCameraId, new EditorCamera());

            WorldManager.SetWorld(world);
            WorldManager.SwitchWorld(world.Name);

            InputSystem input = InputSystem.Instance ?? new InputSystem();
            bool enteredPlayMode = false;

            try
            {
                EngineCore.EnterPlayMode();
                enteredPlayMode = true;
                EngineCore.Pause();

                input.SetMouseKeyDown(MouseCode.Right);
                input.AccumulateMouseUVDelta(new float2(0.1f, 0f));

                EditorCameraSystem camera = new();
                camera.EditorUpdate();

                Transform transform = world.GetComponent<Transform>(EditorCamera.EditorCameraId)!;
                float4 afterFirst = transform.rotation;

                // Nothing moved since the last frame: the view must stay put. Before the fix
                // the delta was still buffered, so every editor frame rotated further.
                camera.EditorUpdate();
                float4 afterSecond = transform.rotation;

                bool looked = !Near(afterFirst, MathUtilities.Quaternion.Identity);
                bool held = Near(afterFirst, afterSecond);
                bool consumed = Near(InputSystem.MouseUVDelta, float2.zero);

                return looked && held && consumed;
            }
            finally
            {
                input.SetMouseKeyUp(MouseCode.Right);
                if (enteredPlayMode) EngineCore.ExitPlayMode();

                if (previousWorld != null)
                {
                    WorldManager.SetWorld(previousWorld);
                    WorldManager.SwitchWorld(previousWorld.Name);
                }
            }
        }

        /// <summary>
        /// float2/3/4 fields must round-trip on a machine whose decimal separator is ','.
        /// </summary>
        private static bool CheckCultureRoundTrip()
        {
            CultureInfo original = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = new CultureInfo("de-DE");

                Transform source = new()
                {
                    position = new float3(1.5f, -2.25f, 3.75f),
                    rotation = new float4(0.1f, 0.2f, 0.3f, 0.4f),
                    scaling = new float3(2.5f, 3.5f, 4.5f),
                };

                Dictionary<string, string> serialized = Serialize.Component(source);
                Transform copy = new();
                Deserialize.SetComponentProperties(copy, serialized);

                return Near(source.position, copy.position)
                    && Near(source.rotation, copy.rotation)
                    && Near(source.scaling, copy.scaling)
                    && serialized["position"].Contains('.');
            }
            finally
            {
                CultureInfo.CurrentCulture = original;
            }
        }

        /// <summary>
        /// Terrain sampling is bilinear-only. Older worlds may still save the retired
        /// interpolation field; loading them must ignore it and keep the other settings.
        /// </summary>
        private static bool CheckTerrainInterpolationFieldRetired()
        {
            SDFTerrain terrain = new() { height = 70f };
            Deserialize.SetComponentProperties(terrain, new Dictionary<string, string>
            {
                ["interpolation"] = "Bicubic",
                ["height"] = "123",
            });
            return terrain.height == 123f;
        }

        /// <summary>
        /// SetVal used to mutate a by-value copy and report success, which silently discarded
        /// every edit made in the inspector's matrix editor.
        /// </summary>
        private static bool CheckMatrixAccessors()
        {
            float4x4 m = float4x4.identity;
            bool wrote = MathUtilities.Matrix.SetVal(ref m, 0, 3, 42f);
            bool rejectedRow4 = !MathUtilities.Matrix.SetVal(ref m, 4, 0, 1f);

            float4x4 product = MathUtilities.Matrix.Multiply(float4x4.identity, m);

            return wrote
                && Math.Abs(m[0, 3] - 42f) < 1e-5f
                && Math.Abs(MathUtilities.Matrix.GetVal(m, 0, 3) - 42f) < 1e-5f
                && rejectedRow4
                && Math.Abs(product[0, 3] - 42f) < 1e-5f;
        }

        private static World BuildSnapshotWorld(out uint first, out uint third, out uint nextBeforeClone)
        {
            World world = new("selftest_snapshot");
            first = world.CreateEntity("A");
            uint second = world.CreateEntity("B");
            third = world.CreateEntity("C");
            world.DestroyEntity(second); // leaves a gap so a renumbering clone would be visible

            world.AddEntityWithId(EditorCamera.EditorCameraId);
            world.AddComponent(EditorCamera.EditorCameraId, new Transform { position = new float3(5, 6, 7) });
            world.AddComponent(EditorCamera.EditorCameraId, new Camera());
            world.AddComponent(EditorCamera.EditorCameraId, new EditorCamera());

            nextBeforeClone = world.NextEntityId;
            return world;
        }

        private static bool CheckSnapshotIds()
        {
            World world = BuildSnapshotWorld(out uint first, out uint third, out uint nextBeforeClone);
            World clone = world.Clone();

            return clone.EntityExists(first)
                && clone.EntityExists(third)
                && clone.NextEntityId == nextBeforeClone
                && !clone.EntityExists(EditorCamera.EditorCameraId);
        }

        private static bool CheckSnapshotEditorCamera()
        {
            World world = BuildSnapshotWorld(out _, out _, out _);
            world.Clone();

            // Cloning must not delete or move the camera in the world it is cloning.
            return world.EntityExists(EditorCamera.EditorCameraId)
                && Near(world.GetComponent<Transform>(EditorCamera.EditorCameraId)!.position, new float3(5, 6, 7));
        }

        private static bool CheckRestoreIds()
        {
            World world = BuildSnapshotWorld(out uint first, out uint third, out uint nextBeforeClone);
            World clone = world.Clone();
            world.RestoreFrom(clone);

            return world.EntityExists(first)
                && world.EntityExists(third)
                && world.NextEntityId == nextBeforeClone
                && world.EntityExists(EditorCamera.EditorCameraId)
                && Near(world.GetComponent<Transform>(EditorCamera.EditorCameraId)!.position, new float3(5, 6, 7));
        }

        /// <summary>
        /// The undo stack used to keep the OLDEST commands after trimming and drop the newest.
        /// </summary>
        private static bool CheckUndoTrimming()
        {
            UndoManager.Clear();

            List<CountingCommand> commands = [];
            for (int i = 0; i < 105; i++)
            {
                CountingCommand command = new();
                commands.Add(command);
                UndoManager.Execute(command);
            }

            UndoManager.Undo();
            bool newestFirst = commands[104].Undone && !commands[103].Undone;

            int undone = 1;
            while (UndoManager.CanUndo)
            {
                UndoManager.Undo();
                undone++;
            }

            bool droppedOldest = !commands[0].Undone && !commands[4].Undone;
            bool keptNewest = commands[5].Undone;

            UndoManager.Clear();
            return newestFirst && droppedOldest && keptNewest && undone == 100;
        }

        /// <summary>
        /// Continuous edits of the same field (slider drags, colour pickers) must collapse to a
        /// single undo entry that restores the value from before the gesture.
        /// </summary>
        private static bool CheckUndoCoalescing()
        {
            World world = new("selftest_undo");
            uint entity = world.CreateEntity("Edited");
            world.AddComponent(entity, new Transform());

            World? previousWorld = WorldManager.CurrentWorld;
            WorldManager.SetWorld(world);
            WorldManager.SwitchWorld(world.Name);

            try
            {
                UndoManager.Clear();

                float3 start = new(0, 0, 0);
                float3 middle = new(1, 0, 0);
                float3 end = new(2, 3, 4);

                UndoManager.Execute(new ModifyFieldCommand(entity, typeof(Transform), "position", start, middle));
                UndoManager.Execute(new ModifyFieldCommand(entity, typeof(Transform), "position", middle, end));

                bool singleEntry = UndoManager.CanUndo;
                UndoManager.Undo();

                Transform transform = WorldManager.CurrentWorld!.GetComponent<Transform>(entity)!;
                bool restored = Near(transform.position, start) && !UndoManager.CanUndo;

                UndoManager.Clear();
                return singleEntry && restored;
            }
            finally
            {
                if (previousWorld != null)
                {
                    WorldManager.SetWorld(previousWorld);
                    WorldManager.SwitchWorld(previousWorld.Name);
                }
            }
        }

        /// <summary>
        /// Noise2D used a normalisation constant ~25x too small and returned a constant ~0.5,
        /// which baked every heightmap flat.
        /// </summary>
        private static bool CheckTerrainNoise()
        {
            float min = float.MaxValue, max = float.MinValue;
            for (int y = 0; y < 48; y++)
            {
                for (int x = 0; x < 48; x++)
                {
                    float n = Rendering.ShaderUtilities.SimplexNoise.Noise2D(new float2(x * 0.15f, y * 0.15f));
                    min = Math.Min(min, n);
                    max = Math.Max(max, n);
                }
            }

            Console.WriteLine($"        noise range = [{min:F4}, {max:F4}]");
            return min < 0.30f && max > 0.70f;
        }

        private static bool CheckAssetTypes()
        {
            MethodInfo? determine = typeof(AssetDatabase).GetMethod(
                "DetermineAssetType", BindingFlags.NonPublic | BindingFlags.Static);
            if (determine == null) return false;

            AssetType cs = (AssetType)determine.Invoke(null, ["Player.cs"])!;
            AssetType hlsl = (AssetType)determine.Invoke(null, ["Sky.hlsl"])!;
            AssetType sdf = (AssetType)determine.Invoke(null, ["Model.dsdf"])!;

            return cs == AssetType.Script && hlsl == AssetType.Shader && sdf == AssetType.DSDF;
        }

        /// <summary>
        /// The generic domain repetition components must be discoverable by the Add
        /// Component menu and survive the world serializer's dictionary form in every
        /// locale. The render path is covered by <c>--cli repetitiontest</c>; this keeps
        /// the persistence/discovery half in the GPU-free CI selftest.
        /// </summary>
        private static bool CheckRepetitionComponents()
        {
            List<Type> types = ScriptAssemblyScope.GetComponentTypes();
            if (!types.Contains(typeof(SDFBoxRepeat)) || !types.Contains(typeof(SDFRotationalRepeat)))
                return false;

            SDFBoxRepeat box = new() { spacing = new float3(3f, 0f, 4f), limits = new float3(5f, 1f, 2f) };
            SDFBoxRepeat boxLoaded = new();
            Deserialize.SetComponentProperties(boxLoaded, Serialize.Component(box));
            SDFBoxRepeat boxClone = (SDFBoxRepeat)box.Clone();
            boxClone.spacing = new float3(9f, 9f, 9f);
            bool boxOk = boxLoaded.spacing.x == 3f && boxLoaded.spacing.y == 0f &&
                         boxLoaded.spacing.z == 4f && boxLoaded.limits.x == 5f &&
                         boxLoaded.limits.y == 1f && boxLoaded.limits.z == 2f &&
                         box.spacing.x == 3f && box.limits.x == 5f;

            SDFRotationalRepeat rot = new() { count = 8, radius = 3.5f, axis = SDFRotationalRepeat.Axis.X };
            SDFRotationalRepeat rotLoaded = new();
            Deserialize.SetComponentProperties(rotLoaded, Serialize.Component(rot));
            SDFRotationalRepeat rotClone = (SDFRotationalRepeat)rot.Clone();
            rotClone.count = 2;
            bool rotOk = rotLoaded.count == 8 && rotLoaded.radius == 3.5f &&
                         rotLoaded.axis == SDFRotationalRepeat.Axis.X && rot.count == 8;
            return boxOk && rotOk;
        }

        /// <summary>
        /// Queries hand back snapshots, so destroying entities while a query is being
        /// enumerated must not throw "Collection was modified". The render thread relies on
        /// this while the editor thread edits the world.
        /// </summary>
        private static bool CheckQuerySnapshot()
        {
            World world = new("selftest_queries");
            for (int i = 0; i < 64; i++)
            {
                uint entity = world.CreateEntity();
                world.AddComponent(entity, new Transform());
            }

            int seen = 0;
            foreach (uint entity in world.Query<Transform>())
            {
                seen++;
                if (seen % 2 == 0) world.DestroyEntity(entity);
            }

            int dataSeen = 0;
            foreach (var (entity, _) in world.QueryData<Transform>())
            {
                dataSeen++;
                if (dataSeen % 3 == 0) world.DestroyEntity(entity);
            }

            int remaining = 0;
            foreach (uint _ in world.Query<Transform>()) remaining++;

            return seen == 64 && dataSeen == 32 && remaining > 0;
        }

        /// <summary>
        /// Log entries are appended from many threads while the console enumerates them on the
        /// UI thread; the snapshot list must never throw under that load.
        /// </summary>
        private static bool CheckLogConcurrency()
        {
            Exception? failure = null;

            Thread[] writers = new Thread[4];
            for (int t = 0; t < writers.Length; t++)
            {
                int writer = t;
                writers[t] = new Thread(() =>
                {
                    try
                    {
                        for (int i = 0; i < 40; i++)
                            Debug.Info($"selftest log line {writer}-{i}");
                    }
                    catch (Exception ex) { failure = ex; }
                });
                writers[t].Start();
            }

            try
            {
                for (int i = 0; i < 60; i++)
                {
                    IReadOnlyList<LogEntry> snapshot = Debug.Logs;
                    foreach (LogEntry entry in snapshot) _ = entry.Message;
                }
            }
            catch (Exception ex) { failure = ex; }

            foreach (Thread writer in writers) writer.Join();
            return failure == null;
        }

        /// <summary>Shared CLI option parsing: both value forms, case-insensitive names and repeated options.</summary>
        private static bool CheckCliArgsParsing()
        {
            string[] args =
            [
                "--cli", "selftest", "--Width", "640", "--out=artifacts/out.png",
                "--filter", "alpha", "--filter=beta", "--ui",
            ];
            string[] filters = CliArgs.GetAll(args, "--filter");
            return CliArgs.GetInt(args, "--width", 0) == 640
                && CliArgs.GetString(args, "--out", string.Empty) == "artifacts/out.png"
                && CliArgs.GetOutputPath(args, "fallback") == "artifacts/out.png"
                && CliArgs.GetOutputPath(["--cli", "x", "--out-dir=artifacts/dir"], "fallback") == "artifacts/dir"
                && CliArgs.GetOutputPath(["--cli", "x"], "fallback") == "fallback"
                && CliArgs.GetOptionalString(args, "--missing") is null
                && CliArgs.GetOptionalInt(args, "--missing") is null
                && CliArgs.GetOptionalFloat(args, "--missing") is null
                && CliArgs.GetFloat(args, "--missing", 2.5f) == 2.5f
                && CliArgs.HasFlag(args, "--UI")
                && filters.Length == 2 && filters[0] == "alpha" && filters[1] == "beta";
        }

        /// <summary>Strict value handling: a flag without a value or with a malformed number is an error.</summary>
        private static bool CheckCliArgsErrors()
        {
            if (!ThrowsArgumentException(() => CliArgs.GetInt(["--cli", "x", "--width"], "--width", 0))) return false;
            if (!ThrowsArgumentException(() => CliArgs.GetInt(["--cli", "x", "--width", "abc"], "--width", 0))) return false;
            if (!ThrowsArgumentException(() => CliArgs.GetFloat(["--cli", "x", "--scale=abc"], "--scale", 1f))) return false;
            if (!ThrowsArgumentException(() => CliArgs.GetOptionalString(["--cli", "x", "--out", "--ui"], "--out"))) return false;
            if (!ThrowsArgumentException(() => CliArgs.GetOptionalFloat(["--cli", "x", "--width"], "--width"))) return false;
            return CliArgs.GetOptionalString(["--cli", "x", "--out=ok"], "--out") == "ok";
        }

        /// <summary>Unknown options are rejected when the command's flag set is enumerated.</summary>
        private static bool CheckCliArgsValidation()
        {
            if (!ThrowsArgumentException(() => CliArgs.Validate(["--cli", "selftest", "--bogus"], []))) return false;
            if (!ThrowsArgumentException(() => CliArgs.Validate(["--cli", "shot", "--width", "640", "--bogus"], ["--width"]))) return false;
            if (!ThrowsArgumentException(() => CliRenderOptions.ValidateShot(["--cli", "shot", "--ocean-foam-state", "0.5"]))) return false;
            if (!ThrowsArgumentException(() => CliRenderOptions.ValidateBench(["--cli", "bench", "--fixed-frame", "2"]))) return false;

            CliArgs.Validate(["--cli", "shot", "--width=640"], ["--width"]);
            CliRenderOptions.ValidateShot(["--cli", "shot", "--ocean-foam", "0.5", "--cloud1-coverage=0.3", "--taa", "--no-ser"]);
            CliRenderOptions.ValidateBench(["--cli", "bench", "--width", "64", "--ocean", "on", "--clouds", "on"]);
            return true;
        }

        private static bool ThrowsArgumentException(Action action)
        {
            try
            {
                action();
                return false;
            }
            catch (ArgumentException)
            {
                return true;
            }
        }

        private static bool Near(float2 a, float2 b) =>
            Math.Abs(a.x - b.x) < 1e-4f && Math.Abs(a.y - b.y) < 1e-4f;

        private static bool Near(float3 a, float3 b) =>
            Math.Abs(a.x - b.x) < 1e-4f && Math.Abs(a.y - b.y) < 1e-4f && Math.Abs(a.z - b.z) < 1e-4f;

        private static bool Near(float4 a, float4 b) =>
            Math.Abs(a.x - b.x) < 1e-4f && Math.Abs(a.y - b.y) < 1e-4f &&
            Math.Abs(a.z - b.z) < 1e-4f && Math.Abs(a.w - b.w) < 1e-4f;

        /// <summary>Command that records whether it was undone.</summary>
        private sealed class CountingCommand : IUndoCommand
        {
            public bool Undone { get; private set; }

            public string Description => "selftest command";

            public void Do() { }

            public void Undo() => Undone = true;
        }
    }
}
