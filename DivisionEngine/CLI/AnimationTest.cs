//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// `DivisionEngine.Editor.exe --cli animationtest` - headless checks for the animation
// timeline model, the field catalog, keying, binding, preview restore, playback and project
// serialization. `--ui` additionally builds the real Animation window offscreen and
// screenshots it.
//
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DivisionEngine.Animations;
using DivisionEngine.Components.FieldAttributes;
using DivisionEngine.Editor.Settings;
using DivisionEngine.Editor.Undo;
using DivisionEngine.Editor.Windowing;
using DivisionEngine.MathUtilities;
using DivisionEngine.Projects;
using DivisionEngine.Serialization;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SkiaSharp;
using Math = System.Math;
using Transform = DivisionEngine.Components.Transform;
using Environment = System.Environment;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Headless regression checks for the animation window's data model and runtime, used by
    /// the CLI and as the fast feedback loop while building the editor UI.
    /// </summary>
    internal static class AnimationTest
    {
        private static int passed;
        private static int failed;
        private static string artifactDirectory = string.Empty;
        private static World? uiWorld;
        private static AnimationSequence? uiSequence;
        private static AnimationClip? uiClip;
        private static uint uiMoverId;
        private static Window? uiWindow;
        private static Border? uiHost;
        private static AnimationWindow? uiView;

        /// <summary>Runs the animation checks. Exits 1 when any check fails.</summary>
        /// <param name="args">CLI arguments: <c>--ui</c> and <c>--out &lt;dir&gt;</c>.</param>
        /// <returns>True when the command was handled.</returns>
        public static bool Run(string[] args)
        {
            passed = 0;
            failed = 0;
            artifactDirectory = GetString(args, "--out",
                Path.Combine(Environment.CurrentDirectory, "artifacts", "animation"));
            Console.WriteLine("divisioncli animationtest: animation timeline checks");

            Check("field catalog finds transform fields", FieldCatalogFindsTransformFields);
            Check("field catalog reports rotation units", FieldCatalogReportsRotationUnits);
            Check("field catalog skips unsupported fields", FieldCatalogSkipsUnsupportedFields);
            Check("field catalog splits vectors and colours", FieldCatalogSplitsVectorsAndColours);
            Check("field catalog reads and writes channels", FieldCatalogReadsAndWritesChannels);
            Check("sequence, track and clip basics hold", SequenceTrackAndClipBasics);
            Check("keying writes all channels of a field", KeyingWritesAllChannels);
            Check("binder samples an interpolated pose", BinderSamplesInterpolatedPose);
            Check("binder maps sequence time through clip in-point", BinderMapsSequenceTimeThroughInPoint);
            Check("binder only applies inside the clip window", BinderOnlyAppliesInsideClipWindow);
            Check("binder applies euler rotation channels", BinderAppliesEulerRotation);
            Check("binder skips muted tracks and missing bindings", BinderSkipsMutedAndMissing);
            Check("binder ignores unsupported or stale properties", BinderIgnoresStaleProperties);
            Check("layered tracks apply in draw order", LayeredTracksApplyInOrder);
            Check("preview restores the scene exactly", PreviewRestoresScene);
            Check("time formatting matches each display mode", TimeFormattingMatchesModes);
            Check("sequence serialization round-trips curves", SequenceSerializationRoundTrips);
            Check("project serialization stores sequences", ProjectSerializationStoresSequences);
            Check("sequence copy restores content for undo", SequenceCopyRestoresContent);
            Check("the window catalog and layouts include the animation window", WindowCatalogIncludesAnimation);
            Check("playback wraps inside the in/out range", PlaybackWrapsRange);
            Check("the playback system is registered as an app system", PlaybackSystemRegistered);
            Check("playback clamps at the out point without looping", PlaybackClampsWithoutLoop);
            Check("play mode entering fires before the state snapshot", PlayModeEnteringFiresBeforeSnapshot);

            if (HasFlag(args, "--ui"))
            {
                if (SetupUi(out string? setupError))
                {
                    Check("UI: the window binds the active sequence", UiBindsSequence);
                    Check("UI: the tab title is the sequence name", UiTitleUsesSequenceName);
                    Check("UI: selecting a clip fills the dope sheet", UiSelectsClipIntoDopeSheet);
                    Check("UI: scrubbing previews the animated pose", UiScrubbingPreviewsPose);
                    Check("UI: the auto-key toggle records a properties edit", UiAutoKeyRecordsFieldEdit);
                    Check("UI: undo removes a recorded key", UiUndoRemovesRecordedKey);
                    Check("UI: Play drives the shared engine play mode", UiPlayDrivesEnginePlayMode);
                    Check("UI: Pause updates shared playback state and raises the pause event", UiPauseUpdatesSharedState);
                    Check("UI: the main Advance Frame button steps the animation", UiMainAdvanceFrameStepsAnimation);
                    Check("UI: transform-drag auto-key keeps the moved pose", UiTransformDragRecordKeepsMovedPose);
                    Check("UI: scrubbing and play apply the transform recorded by a drag", UiScrubbingAndPlayApplyRecordedDrag);
                    Check("UI: the Curves pane hosts a channel curve", UiCurvesPaneShowsChannel);
                    Check("UI: the Dope Sheet pane lays out its rows", UiDopeSheetPaneLaysOut);
                    Check("UI: a track can be added from the selection", UiAddTrackFromSelection);
                    Check("UI: timeline and key editor render to PNG", UiRendersArtifacts);
                    Check("UI: the sequence actions menu is anchored to its button and Delete Sequence removes it", UiSequenceDeleteFlow);
                    Check("UI: the app data template builds the window", UiDataTemplateBuildsWindow);
                    TeardownUi();
                }
                else
                {
                    failed++;
                    Console.WriteLine($"  FAIL  UI: harness setup: {setupError}");
                }
            }

            Console.WriteLine();
            Console.WriteLine($"{{\"checks\":{passed + failed},\"passed\":{passed},\"failed\":{failed}}}");
            Console.WriteLine(failed == 0 ? "animationtest: PASS" : "animationtest: FAIL");

            DivisionCLI.SetExitCode(failed == 0 ? 0 : 1);
            return true;
        }

        // ================================ catalog ================================

        private static (bool, string?) FieldCatalogFindsTransformFields()
        {
            IReadOnlyList<AnimatableField> fields = AnimationFieldCatalog.GetFields(typeof(Transform));
            string names = string.Join(",", fields.Select(field => field.FieldName));
            if (!fields.Any(field => field.FieldName == nameof(Transform.position)))
                return (false, $"position missing from [{names}]");
            if (!fields.Any(field => field.FieldName == nameof(Transform.rotation)))
                return (false, $"rotation missing from [{names}]");
            if (!fields.Any(field => field.FieldName == nameof(Transform.scaling)))
                return (false, $"scaling missing from [{names}]");

            AnimatableField position = AnimationFieldCatalog.FindField(typeof(Transform), nameof(Transform.position))!;
            if (position.Kind != AnimationValueKind.Vector3 || position.Channels.Count != 3)
                return (false, $"position was {position.Kind} with {position.Channels.Count} channels");
            if (position.DisplayName != "Position")
                return (false, $"position display name was '{position.DisplayName}'");
            return (true, null);
        }

        private static (bool, string?) FieldCatalogReportsRotationUnits()
        {
            AnimatableField rotation = AnimationFieldCatalog.FindField(typeof(Transform), nameof(Transform.rotation))!;
            if (rotation.Kind != AnimationValueKind.EulerRotation || rotation.Channels.Count != 3)
                return (false, $"rotation was {rotation.Kind} with {rotation.Channels.Count} channels");
            if (!rotation.Degrees) return (false, "Transform rotation should be in degrees");

            Transform transform = new()
            {
                rotation = DivisionEngine.MathUtilities.Math.EulerToQuaternion(new float3(0f, 0.5f, 0f))
            };
            float yawDegrees = rotation.GetChannelValue(transform, 1);
            return Near(yawDegrees, 0.5f * DivisionEngine.MathUtilities.Math.Rad2Deg, 0.01f, "yaw degrees");
        }

        private static (bool, string?) FieldCatalogSkipsUnsupportedFields()
        {
            IReadOnlyList<AnimatableField> fields = AnimationFieldCatalog.GetFields(typeof(AnimationTestProbe));
            string names = string.Join(",", fields.Select(field => field.FieldName));
            if (fields.Any(field => field.FieldName == nameof(AnimationTestProbe.ignoredCurve)))
                return (false, $"curve field should not be animatable: [{names}]");
            if (fields.Any(field => field.FieldName == nameof(AnimationTestProbe.ignoredText)))
                return (false, $"string field should not be animatable: [{names}]");
            if (fields.Any(field => field.FieldName == nameof(AnimationTestProbe.hiddenFloat)))
                return (false, $"hidden field should not be animatable: [{names}]");
            if (!fields.Any(field => field.FieldName == "secretScale"))
                return (false, $"attributed private field should be animatable: [{names}]");
            if (fields.Count != 7)
                return (false, $"expected 7 animatable fields, found [{names}]");
            return (true, null);
        }

        private static (bool, string?) FieldCatalogSplitsVectorsAndColours()
        {
            AnimatableField direction = AnimationFieldCatalog.FindField(typeof(AnimationTestProbe), "direction")!;
            AnimatableField tint = AnimationFieldCatalog.FindField(typeof(AnimationTestProbe), "tint")!;
            AnimatableField rotation = AnimationFieldCatalog.FindField(typeof(AnimationTestProbe), "rotation")!;
            AnimatableField enabled = AnimationFieldCatalog.FindField(typeof(AnimationTestProbe), "enabled")!;
            if (direction.Channels.Count != 3 || direction.Channels[1].Name != "Y")
                return (false, $"direction channels were {direction.Channels.Count}");
            if (tint.Kind != AnimationValueKind.Color || tint.Channels.Count != 4)
                return (false, $"tint was {tint.Kind} with {tint.Channels.Count} channels");
            if (!tint.ShowAlpha) return (false, "tint should animate alpha");
            if (rotation.Kind != AnimationValueKind.EulerRotation || rotation.Channels.Count != 3)
                return (false, $"rotation was {rotation.Kind}");
            if (enabled.Kind != AnimationValueKind.Boolean)
                return (false, $"enabled was {enabled.Kind}");
            return (true, null);
        }

        private static (bool, string?) FieldCatalogReadsAndWritesChannels()
        {
            AnimationTestProbe probe = new()
            {
                direction = new float3(1f, 2f, 3f),
                tint = new float4(0.1f, 0.2f, 0.3f, 0.4f),
                speed = 2.5f,
                count = 7,
                enabled = true,
            };
            AnimatableField direction = AnimationFieldCatalog.FindField(typeof(AnimationTestProbe), "direction")!;
            AnimatableField tint = AnimationFieldCatalog.FindField(typeof(AnimationTestProbe), "tint")!;
            AnimatableField speed = AnimationFieldCatalog.FindField(typeof(AnimationTestProbe), "speed")!;

            if (direction.GetChannelValue(probe, 1) != 2f) return (false, "direction Y did not read back");
            if (tint.GetChannelValue(probe, 3) != 0.4f) return (false, "tint alpha did not read back");

            direction.SetChannelValues(probe, [10f, null, 30f]);
            if (probe.direction.x != 10f || probe.direction.y != 2f || probe.direction.z != 30f)
                return (false, $"direction write produced {probe.direction.x},{probe.direction.y},{probe.direction.z}");

            speed.SetChannelValues(probe, [4.25f]);
            return Near(probe.speed, 4.25f, 1e-5f, "speed");
        }

        // ================================ sequence ================================

        private static (bool, string?) SequenceTrackAndClipBasics()
        {
            AnimationSequence sequence = new("Basics") { Duration = 6f, FramesPerSecond = 30f, InPoint = 1f, OutPoint = 5f };
            AnimationTrack track = sequence.AddTrack(null, 12, "Mover");
            AnimationClip clip = track.AddClip(0.5f, 2f);

            if (sequence.Tracks.Count != 1) return (false, "track was not added");
            if (track.ClipAtTime(1f) != clip) return (false, "clip was not found inside its range");
            if (track.ClipAtTime(3f) != null) return (false, "clip was found outside its range");
            if (track.ClipAtTime(2.5f) != null) return (false, "clip end should be exclusive");
            if (Math.Abs(sequence.FrameDuration - (1f / 30f)) > 1e-6f)
                return (false, $"frame duration was {sequence.FrameDuration}");

            sequence.SetPlayhead(99f);
            if (sequence.Playhead != 6f) return (false, $"playhead clamped to {sequence.Playhead}");

            sequence.Normalize();
            if (sequence.InPoint > sequence.OutPoint) return (false, "in/out range inverted");
            if (track.BoundEntityId != 12 || track.BoundEntityName != "Mover")
                return (false, "binding was not stored");
            return (true, null);
        }

        private static (bool, string?) KeyingWritesAllChannels()
        {
            Transform transform = new() { position = new float3(1f, 2f, 3f) };
            AnimatableField position = AnimationFieldCatalog.FindField(typeof(Transform), nameof(Transform.position))!;
            AnimationClip clip = new() { Start = 0f, Length = 4f, InPoint = 0f };

            bool keyed = AnimationBinder.KeyField(clip, position, transform, 1f);
            AnimationProperty? property = clip.FindProperty(position.ComponentTypeName, position.FieldName);
            if (!keyed || property == null) return (false, "key was not written");
            if (property.Channels.Count != 3 || property.Channels.Any(channel => channel.Curve.Length != 1))
                return (false, "not every position channel got one key");
            if (Math.Abs(property.Channels[0].Curve[0].time - 1f) > 1e-4f)
                return (false, $"key local time was {property.Channels[0].Curve[0].time}");

            AnimationBinder.SetKey(property.Channels[1], clip, 3f, 8f);
            if (property.Channels[1].Curve.Length != 2)
                return (false, "second key was not added");
            return (true, null);
        }

        // ================================= binder =================================

        private static (bool, string?) BinderSamplesInterpolatedPose()
        {
            (World world, uint entity, Transform transform) = CreateMover();
            AnimationSequence sequence = BuildPositionSequence(entity, transform, 0f, 2f, new float3(0f, 0f, 0f),
                new float3(2f, 0f, 0f));
            transform.position = new float3(9f, 9f, 9f);

            AnimationApplyResult result = AnimationBinder.Apply(world, sequence, 1f);
            if (result.FieldsWritten != 1) return (false, $"expected 1 field written, got {result.FieldsWritten}");
            return Near(transform.position.x, 1f, 0.01f, "sampled position.x");
        }

        private static (bool, string?) BinderMapsSequenceTimeThroughInPoint()
        {
            (World world, uint entity, Transform transform) = CreateMover();
            AnimationSequence sequence = new("InPoint") { Duration = 6f };
            AnimationTrack track = sequence.AddTrack("Mover", entity);
            AnimationClip clip = track.AddClip(1f, 4f);
            clip.InPoint = 1f;

            AnimatableField position = AnimationFieldCatalog.FindField(typeof(Transform), nameof(Transform.position))!;
            transform.position = new float3(0f, 0f, 0f);
            AnimationBinder.KeyField(clip, position, transform, 2f);
            transform.position = new float3(2f, 0f, 0f);
            AnimationBinder.KeyField(clip, position, transform, 4f);

            transform.position = new float3(9f, 9f, 9f);
            AnimationBinder.Apply(world, sequence, 3f);
            return Near(transform.position.x, 1f, 0.01f, "in-point adjusted sample");
        }

        private static (bool, string?) BinderOnlyAppliesInsideClipWindow()
        {
            (World world, uint entity, Transform transform) = CreateMover();
            AnimationSequence sequence = new("Window") { Duration = 6f };
            AnimationTrack track = sequence.AddTrack("Mover", entity);
            AnimationClip clip = track.AddClip(2f, 2f);
            AnimatableField position = AnimationFieldCatalog.FindField(typeof(Transform), nameof(Transform.position))!;
            AnimationBinder.KeyField(clip, position, transform, 2f);
            transform.position = new float3(4f, 4f, 4f);

            AnimationApplyResult result = AnimationBinder.Apply(world, sequence, 1f);
            if (result.ClipsApplied != 0) return (false, "clip applied before its window");
            if (transform.position.x != 4f) return (false, "position changed outside the clip window");
            return (true, null);
        }

        private static (bool, string?) BinderAppliesEulerRotation()
        {
            (World world, uint entity, Transform transform) = CreateMover();
            AnimationSequence sequence = new("Rotation") { Duration = 4f };
            AnimationTrack track = sequence.AddTrack("Mover", entity);
            AnimationClip clip = track.AddClip(0f, 4f);
            AnimatableField rotation = AnimationFieldCatalog.FindField(typeof(Transform), nameof(Transform.rotation))!;

            transform.rotation = Quaternion.Identity;
            AnimationBinder.KeyField(clip, rotation, transform, 0f);
            transform.rotation = DivisionEngine.MathUtilities.Math.EulerToQuaternion(
                new float3(0f, DivisionEngine.MathUtilities.Math.PI / 2f, 0f));
            AnimationBinder.KeyField(clip, rotation, transform, 2f);

            transform.rotation = Quaternion.Identity;
            AnimationBinder.Apply(world, sequence, 1f);
            float3 euler = DivisionEngine.MathUtilities.Math.QuaternionToEuler(transform.rotation);
            return Near(euler.y, DivisionEngine.MathUtilities.Math.PI / 4f, 0.02f, "mid rotation yaw");
        }

        private static (bool, string?) BinderSkipsMutedAndMissing()
        {
            (World world, uint entity, Transform transform) = CreateMover();
            AnimationSequence sequence = new("Muted") { Duration = 4f };
            AnimationTrack track = sequence.AddTrack("Mover", entity);
            AnimationClip clip = track.AddClip(0f, 4f);
            AnimatableField position = AnimationFieldCatalog.FindField(typeof(Transform), nameof(Transform.position))!;
            AnimationBinder.KeyField(clip, position, transform, 0f);
            transform.position = new float3(6f, 0f, 0f);

            track.Muted = true;
            AnimationApplyResult muted = AnimationBinder.Apply(world, sequence, 1f);
            if (muted.ClipsApplied != 0) return (false, "muted track still applied");
            track.Muted = false;

            track.BoundEntityId = 999999;
            AnimationApplyResult missing = AnimationBinder.Apply(world, sequence, 1f);
            if (missing.ClipsApplied != 0) return (false, "missing binding still applied");
            return (true, null);
        }

        private static (bool, string?) BinderIgnoresStaleProperties()
        {
            (World world, uint entity, Transform transform) = CreateMover();
            AnimationSequence sequence = new("Stale") { Duration = 4f };
            AnimationTrack track = sequence.AddTrack("Mover", entity);
            AnimationClip clip = track.AddClip(0f, 4f);

            AnimationProperty stale = new()
            {
                ComponentType = "DivisionEngine.Components.NoSuchComponent",
                FieldName = "position",
                Kind = AnimationValueKind.Vector3,
                DisplayName = "Position",
                Channels =
                [
                    new AnimationChannel { Index = 0, Name = "X" },
                    new AnimationChannel { Index = 1, Name = "Y" },
                    new AnimationChannel { Index = 2, Name = "Z" },
                ],
            };
            AnimationBinder.SetKey(stale.Channels[0], clip, 0f, 5f);
            clip.Properties.Add(stale);

            AnimationApplyResult result = AnimationBinder.Apply(world, sequence, 1f);
            if (result.FieldsWritten != 0) return (false, $"stale property wrote {result.FieldsWritten} fields");
            if (result.MissingBindings == 0) return (false, "stale binding was not reported");
            if (transform.position.x == 5f) return (false, "stale property leaked into the scene");
            return (true, null);
        }

        private static (bool, string?) LayeredTracksApplyInOrder()
        {
            (World world, uint entity, Transform transform) = CreateMover();
            AnimationSequence sequence = new("Layers") { Duration = 4f };
            AnimationTrack lower = sequence.AddTrack("Lower", entity);
            AnimationTrack upper = sequence.AddTrack("Upper", entity);
            AnimatableField position = AnimationFieldCatalog.FindField(typeof(Transform), nameof(Transform.position))!;

            AnimationClip lowerClip = lower.AddClip(0f, 4f);
            transform.position = new float3(1f, 0f, 0f);
            AnimationBinder.KeyField(lowerClip, position, transform, 0f);

            AnimationClip upperClip = upper.AddClip(0f, 4f);
            transform.position = new float3(2f, 0f, 0f);
            AnimationBinder.KeyField(upperClip, position, transform, 0f);

            transform.position = new float3(9f, 9f, 9f);
            AnimationBinder.Apply(world, sequence, 1f);
            return Near(transform.position.x, 2f, 1e-4f, "upper track should win");
        }

        // ================================ preview =================================

        private static (bool, string?) PreviewRestoresScene()
        {
            (World world, uint entity, Transform transform) = CreateMover();
            AnimationSequence sequence = BuildPositionSequence(entity, transform, 0f, 2f, new float3(0f, 0f, 0f),
                new float3(2f, 0f, 0f));
            sequence.SetPlayhead(1f);
            transform.position = new float3(7f, 7f, 7f);

            AnimationScenePreview preview = new();
            preview.Show(sequence, world);
            if (!Near(transform.position.x, 1f, 0.01f, "preview pose").Item1)
                return (false, $"preview did not apply: {transform.position.x}");

            preview.Seek(0.5f);
            if (!Near(transform.position.x, 0.5f, 0.01f, "preview seek").Item1)
                return (false, $"preview seek did not apply: {transform.position.x}");

            preview.Hide();
            if (!Near(transform.position.x, 7f, 1e-4f, "restored position").Item1)
                return (false, $"position was not restored: {transform.position.x}");
            return (true, null);
        }

        // ================================ playback ================================

        private static (bool, string?) PlaybackWrapsRange()
        {
            (World world, uint entity, Transform transform) = CreateMover();
            AnimationSequence sequence = new("Wrap") { Duration = 6f, InPoint = 1f, OutPoint = 3f, Loop = true };
            AnimationTrack track = sequence.AddTrack("Mover", entity);
            AnimationClip clip = track.AddClip(0f, 6f);
            AnimatableField position = AnimationFieldCatalog.FindField(typeof(Transform), nameof(Transform.position))!;
            AnimationBinder.KeyField(clip, position, transform, 0f);
            sequence.SetPlayhead(2.5f);

            AnimationPlaybackSystem.Advance(sequence, world, 1f);
            return Near(sequence.Playhead, 1.5f, 0.001f, "wrapped playhead");
        }

        private static (bool, string?) PlaybackSystemRegistered()
        {
            AnimationPlaybackSystem? system = AppSystems.Get<AnimationPlaybackSystem>();
            if (system == null) return (false, "the animation playback system was not discovered");
            if (system.Scope != SystemScope.App) return (false, "the playback system is not app-scoped");
            if (system.Priority <= 0) return (false, "the playback system should run after default app systems");
            return (true, null);
        }

        private static (bool, string?) PlaybackClampsWithoutLoop()
        {
            AnimationSequence sequence = new("Clamp") { Duration = 6f, InPoint = 1f, OutPoint = 3f, Loop = false };
            sequence.SetPlayhead(2.9f);
            AnimationPlaybackSystem.Advance(sequence, null, 0.5f);
            return Near(sequence.Playhead, 3f, 0.001f, "clamped playhead");
        }

        private static (bool, string?) PlayModeEnteringFiresBeforeSnapshot()
        {
            if (EngineCore.IsInPlayMode) EngineCore.ExitPlayMode();

            World world = new($"AnimationTest_PlayMode_{Guid.NewGuid():N}");
            uint entity = world.CreateTransformEntity("PlayModeMover");
            Transform transform = world.GetComponent<Transform>(entity)!;
            transform.position = new float3(1f, 2f, 3f);
            WorldManager.LoadWorld(world);

            bool sawEventOutsidePlayMode = false;
            void OnEntering()
            {
                sawEventOutsidePlayMode = !EngineCore.IsInPlayMode;
                // Stand in for an edit-mode preview being hidden before the snapshot.
                transform.position = new float3(0f, 0f, 0f);
            }

            EngineCore.PlayModeEntering += OnEntering;
            try
            {
                EngineCore.EnterPlayMode();
                transform.position = new float3(9f, 9f, 9f);
            }
            finally
            {
                EngineCore.PlayModeEntering -= OnEntering;
            }

            if (EngineCore.IsInPlayMode) EngineCore.ExitPlayMode();
            if (!sawEventOutsidePlayMode) return (false, "PlayModeEntering fired after play mode started");
            // RestoreFrom replaces component instances with clones of the snapshot, so the
            // transform captured before play mode is now stale; re-read it from the world.
            Transform restored = world.GetComponent<Transform>(entity)!;
            return Near(restored.position.x, 0f, 1e-4f, "restored pre-play position");
        }

        // ============================== formatting ================================

        private static (bool, string?) TimeFormattingMatchesModes()
        {
            if (AnimationSequence.FormatTime(1.5f, SequenceTimeDisplay.Timecode, 30f) != "00:00:01:15")
                return (false, AnimationSequence.FormatTime(1.5f, SequenceTimeDisplay.Timecode, 30f));
            if (AnimationSequence.FormatTime(1.5f, SequenceTimeDisplay.Frames, 30f) != "45")
                return (false, AnimationSequence.FormatTime(1.5f, SequenceTimeDisplay.Frames, 30f));
            if (AnimationSequence.FormatTime(1.5f, SequenceTimeDisplay.Seconds, 30f) != "1.50s")
                return (false, AnimationSequence.FormatTime(1.5f, SequenceTimeDisplay.Seconds, 30f));
            return (true, null);
        }

        // ============================== serialization =============================

        private static (bool, string?) SequenceSerializationRoundTrips()
        {
            (_, uint entity, Transform transform) = CreateMover();
            AnimationSequence sequence = BuildPositionSequence(entity, transform, 0f, 2f,
                new float3(1f, 2f, 3f), new float3(4f, 5f, 6f));
            sequence.Name = "Round Trip";
            sequence.TimeDisplay = SequenceTimeDisplay.Frames;
            sequence.Tracks[0].Clips[0].Properties[0].Channels[0].Curve[0] =
                new CurveKey(0f, 1f, 0.5f, -0.5f);

            string curveText = sequence.Tracks[0].Clips[0].Properties[0].Channels[0].Curve.ToString();
            AnimationSequence clone = sequence.Clone();
            string cloneCurveText = clone.Tracks[0].Clips[0].Properties[0].Channels[0].Curve.ToString();
            if (curveText != cloneCurveText) return (false, "clone changed curve text");

            string json = Serialize.Default(sequence);
            if (!json.Contains("(Curve:", StringComparison.Ordinal))
                return (false, "serialized sequence does not use curve text");
            AnimationSequence? parsed = Deserialize.Default<AnimationSequence>(json);
            if (parsed == null) return (false, "sequence JSON did not deserialize");
            if (parsed.Name != "Round Trip" || parsed.Tracks.Count != 1 || parsed.Tracks[0].Clips.Count != 1)
                return (false, "sequence shape was not preserved");
            string parsedCurve = parsed.Tracks[0].Clips[0].Properties[0].Channels[0].Curve.ToString();
            if (parsedCurve != curveText) return (false, "curve keys changed across JSON");
            if (parsed.Tracks[0].BoundEntityId != entity) return (false, "entity binding changed across JSON");
            return (true, null);
        }

        private static (bool, string?) ProjectSerializationStoresSequences()
        {
            (_, uint entity, Transform transform) = CreateMover();
            AnimationSequence sequence = BuildPositionSequence(entity, transform, 0f, 2f,
                new float3(0f, 0f, 0f), new float3(1f, 0f, 0f));
            DivisionProject project = new("AnimationSerializeTest")
            {
                Sequences = [sequence],
                ActiveSequenceId = sequence.Id,
                EditorLayout = new EditorLayoutData()
            };

            string json = Serialize.Default(project);
            DivisionProject? parsed = Deserialize.Default<DivisionProject>(json);
            if (parsed == null) return (false, "project JSON did not deserialize");
            if (parsed.Sequences.Count != 1) return (false, $"expected 1 sequence, got {parsed.Sequences.Count}");
            if (parsed.ActiveSequenceId != sequence.Id) return (false, "active sequence id was not saved");
            if (parsed.Sequences[0].Tracks[0].Clips[0].Properties.Count == 0)
                return (false, "sequenced properties were lost");
            return (true, null);
        }

        private static (bool, string?) SequenceCopyRestoresContent()
        {
            (_, uint entity, Transform transform) = CreateMover();
            AnimationSequence sequence = BuildPositionSequence(entity, transform, 0f, 2f,
                new float3(0f, 0f, 0f), new float3(1f, 0f, 0f));
            sequence.Playhead = 1.25f;
            AnimationSequence snapshot = sequence.Clone();
            string trackId = sequence.Tracks[0].Id;

            sequence.Tracks[0].Clips[0].Length = 9f;
            sequence.Tracks[0].Name = "Changed";
            sequence.AddTrack("Extra", entity);
            sequence.Playhead = 3f;

            sequence.CopyFrom(snapshot);
            if (sequence.Tracks.Count != 1 || sequence.Tracks[0].Name != "Mover")
                return (false, "copy did not restore track content");
            if (Math.Abs(sequence.Tracks[0].Clips[0].Length - 6f) > 1e-4f)
                return (false, "copy did not restore clip length");
            if (sequence.Tracks[0].Id != trackId) return (false, "copy changed track identity");
            if (Math.Abs(sequence.Playhead - 3f) > 1e-4f)
                return (false, "copy should keep the live playhead");
            return (true, null);
        }

        private static (bool, string?) WindowCatalogIncludesAnimation()
        {
            EditorWindowCatalogEntry? entry = EditorWindowCatalog.Entries.FirstOrDefault(
                candidate => candidate.ViewModelType == typeof(ViewModels.AnimationWindowViewModel));
            if (entry == null) return (false, "the window catalog has no Animation entry");
            if (!entry.AllowedZones.Contains("bottom"))
                return (false, "the Animation window is not allowed in the bottom zone");

            EditorLayoutPreset? animationPreset = EditorLayoutPresets.All.FirstOrDefault(
                preset => preset.Id == "animation");
            if (animationPreset == null) return (false, "the built-in Animation layout is missing");
            if (!LayoutContainsTab(animationPreset.Create().DockTree, "AnimationWindow"))
                return (false, "the Animation layout does not include the animation window");
            return (true, null);
        }

        private static bool LayoutContainsTab(EditorDockNodeData? node, string typeName)
        {
            if (node == null) return false;
            if (string.Equals(node.Type, "group", StringComparison.OrdinalIgnoreCase))
                return node.Tabs.Any(tab => string.Equals(tab, typeName, StringComparison.Ordinal));
            return node.Children.Any(child => LayoutContainsTab(child, typeName));
        }

        // ================================= helpers ================================

        // =============================== UI harness ===============================

        private static bool SetupUi(out string? error)
        {
            error = null;
            try
            {
                Directory.CreateDirectory(artifactDirectory);
                EditorProgram.BuildAvaloniaApp().SetupWithoutStarting();

                uiWorld = new World($"AnimationTest_Ui_{Guid.NewGuid():N}");
                uiMoverId = uiWorld.CreateTransformEntity("Mover");
                Transform mover = uiWorld.GetComponent<Transform>(uiMoverId)!;
                mover.position = new float3(0f, 1f, 0f);
                uint propId = uiWorld.CreateTransformEntity("Prop");
                Transform prop = uiWorld.GetComponent<Transform>(propId)!;
                prop.scaling = new float3(1f, 1f, 1f);
                WorldManager.LoadWorld(uiWorld);

                AnimationWorkspace.ResetForTests();
                uiSequence = AnimationWorkspace.CreateSequence("UI Sequence");
                uiSequence.Duration = 8f;
                uiSequence.OutPoint = 8f;
                uiSequence.Normalize();

                AnimatableField positionField =
                    AnimationFieldCatalog.FindField(typeof(Transform), nameof(Transform.position))!;
                AnimatableField scalingField =
                    AnimationFieldCatalog.FindField(typeof(Transform), nameof(Transform.scaling))!;

                AnimationTrack track = uiSequence.AddTrack("Mover", uiMoverId, "Mover");
                uiClip = track.AddClip(0f, 6f);
                mover.position = new float3(0f, 1f, 0f);
                AnimationBinder.KeyField(uiClip, positionField, mover, 0f);
                mover.position = new float3(4f, 1f, 0f);
                AnimationBinder.KeyField(uiClip, positionField, mover, 4f);
                mover.position = new float3(0f, 1f, 0f);

                AnimationTrack propTrack = uiSequence.AddTrack("Prop", propId, "Prop");
                AnimationClip propClip = propTrack.AddClip(1f, 5f);
                AnimationBinder.KeyField(propClip, scalingField, prop, 1f);
                prop.scaling = new float3(2f, 2f, 2f);
                AnimationBinder.KeyField(propClip, scalingField, prop, 5f);
                prop.scaling = new float3(1f, 1f, 1f);
                uiSequence.SetPlayhead(0f);

                uiView = new AnimationWindow
                {
                    DataContext = new ViewModels.AnimationWindowViewModel(),
                };
                uiHost = new Border
                {
                    Width = 1280,
                    Height = 560,
                    Child = uiView,
                };
                uiWindow = new Window
                {
                    Width = 1400,
                    Height = 700,
                    Content = uiHost,
                    Background = Brushes.Black,
                    ShowInTaskbar = false,
                    ShowActivated = false,
                    WindowDecorations = WindowDecorations.None,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Position = new PixelPoint(-20000, -20000),
                };
                uiWindow.Show();
                Pump();
                LayoutUi(1280, 560);
                return true;
            }
            catch (Exception ex)
            {
                error = $"{ex.GetType().Name}: {ex.Message}";
                Console.Error.WriteLine(ex);
                return false;
            }
        }

        private static void TeardownUi()
        {
            try
            {
                uiWindow?.Close();
                EngineCore.Stop();
                AnimationPlaybackSystem.SetActive(null, null);
                AnimationRecordService.Configure(null, null, null);
                if (uiWorld != null && WorldManager.IsWorldLoaded(uiWorld)) WorldManager.UnloadWorld(uiWorld);
                AnimationWorkspace.ResetForTests();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"        UI teardown: {ex.Message}");
            }
        }

        private static void LayoutUi(double width, double height)
        {
            if (uiHost == null) return;
            uiHost.Measure(new Size(width, height));
            uiHost.Arrange(new Rect(0, 0, width, height));
            Pump();
        }

        private static void Pump()
        {
            Dispatcher.UIThread.RunJobs();
            Dispatcher.UIThread.RunJobs(DispatcherPriority.Background);
            Dispatcher.UIThread.RunJobs();
        }

        private static (bool, string?) UiBindsSequence()
        {
            if (uiView?.Timeline.Sequence == null) return (false, "the timeline has no sequence");
            if (!ReferenceEquals(uiView.Timeline.Sequence, uiSequence))
                return (false, "the timeline did not bind the workspace's active sequence");
            if (uiView.Timeline.Sequence.Tracks.Count != 2)
                return (false, $"expected 2 tracks, found {uiView.Timeline.Sequence.Tracks.Count}");
            return (true, null);
        }

        private static (bool, string?) UiTitleUsesSequenceName()
        {
            if (uiView?.DataContext is not ViewModels.AnimationWindowViewModel viewModel ||
                uiSequence == null)
                return (false, "no view model or sequence");
            if (viewModel.Title != uiSequence.Name)
                return (false, $"tab title was '{viewModel.Title}', expected '{uiSequence.Name}'");
            if (viewModel.Title.Contains('\u2014', StringComparison.Ordinal))
                return (false, "the tab title still contains the old separator text");
            return (true, null);
        }

        private static (bool, string?) UiSelectsClipIntoDopeSheet()
        {
            if (uiView == null || uiClip == null) return (false, "no view/clip");
            uiView.SelectClipForTest(uiClip);
            Pump();
            if (!ReferenceEquals(uiView.DopeSheet.ActiveClip, uiClip))
                return (false, "the dope sheet did not receive the selected clip");
            if (uiClip.Properties.Count != 1)
                return (false, $"expected 1 animated property, found {uiClip.Properties.Count}");
            return (true, null);
        }

        private static (bool, string?) UiScrubbingPreviewsPose()
        {
            if (uiView == null || uiWorld == null) return (false, "no view/world");
            uiView.SetPlayheadForTest(2f);
            Pump();
            Transform mover = uiWorld.GetComponent<Transform>(uiMoverId)!;
            return Near(mover.position.x, 2f, 0.02f, "previewed position.x");
        }

        private static (bool, string?) UiAutoKeyRecordsFieldEdit()
        {
            if (uiView == null || uiWorld == null || uiClip == null) return (false, "no view/clip");
            AnimationRecordService.SetRecording(true);
            Selection.SelectEntity(uiMoverId, uiWorld);
            AnimationSequence sequence = AnimationWorkspace.Active!;
            AnimationClip clip = sequence.Tracks[0].Clips[0];
            AnimationProperty property = clip.Properties[0];
            int before = property.Channels[0].Curve.Length;

            Transform mover = uiWorld.GetComponent<Transform>(uiMoverId)!;
            System.Reflection.FieldInfo field = typeof(Transform).GetField(nameof(Transform.position))!;
            PropertiesWindow.ApplyFieldEditForCustomEditor(uiWorld, uiMoverId, mover, field,
                new float3(2.5f, 1f, 0f));
            Pump();

            AnimationClip liveClip = sequence.Tracks[0].Clips[0];
            AnimationProperty? liveProperty = liveClip.Properties.FirstOrDefault();
            if (liveProperty == null) return (false, "the recorded property disappeared");
            int after = liveProperty.Channels[0].Curve.Length;
            AnimationRecordService.SetRecording(false);
            if (after != before + 1) return (false, $"expected {before + 1} keys, found {after}");
            return (true, null);
        }

        private static (bool, string?) UiUndoRemovesRecordedKey()
        {
            if (uiSequence == null) return (false, "no sequence");
            AnimationClip clip = uiSequence.Tracks[0].Clips[0];
            int beforeUndo = clip.Properties[0].Channels[0].Curve.Length;
            UndoManager.Undo();
            Pump();
            AnimationClip afterUndoClip = uiSequence.Tracks[0].Clips[0];
            int afterUndo = afterUndoClip.Properties[0].Channels[0].Curve.Length;
            if (afterUndo != beforeUndo - 1)
                return (false, $"expected {beforeUndo - 1} keys after undo, found {afterUndo}");
            uiClip = afterUndoClip;
            return (true, null);
        }

        private static (bool, string?) UiPlayDrivesEnginePlayMode()
        {
            if (uiView == null || uiSequence == null) return (false, "no view/sequence");
            if (EngineCore.IsInPlayMode) EngineCore.ExitPlayMode();
            uiView.SetPlayheadForTest(1f);
            uiView.TogglePlayModeForTest();
            Pump();
            bool playing = EngineCore.IsInPlayMode;
            bool bound = ReferenceEquals(AnimationPlaybackSystem.ActiveSequence, uiSequence);
            uiView.TogglePlayModeForTest();
            Pump();
            bool stopped = !EngineCore.IsInPlayMode;
            if (!playing) return (false, "the Play button did not enter engine play mode");
            if (!bound) return (false, "playback did not bind the active sequence");
            if (!stopped) return (false, "the Stop button did not exit engine play mode");

            // Stop rewinds to the in point by default.
            AnimationSequence sequence = AnimationWorkspace.Active!;
            if (Math.Abs(sequence.Playhead - sequence.InPoint) > 0.001f)
                return (false, $"stop left the playhead at {sequence.Playhead:0.###}, expected {sequence.InPoint:0.###}");

            // The rewind is a setting; turning it off keeps the stopped position.
            EditorSettings settings = EditorSettings.Instance;
            bool original = settings.ResetPlayheadOnStop;
            try
            {
                settings.ResetPlayheadOnStop = false;
                uiView.SetPlayheadForTest(2f);
                uiView.TogglePlayModeForTest();
                Pump();
                uiView.TogglePlayModeForTest();
                Pump();
                if (Math.Abs(sequence.Playhead - 2f) > 0.001f)
                    return (false, $"stop rewound to {sequence.Playhead:0.###} even though the setting was off");
            }
            finally
            {
                settings.ResetPlayheadOnStop = original;
                uiView.SetPlayheadForTest(1f);
            }
            return (true, null);
        }

        private static (bool, string?) UiPauseUpdatesSharedState()
        {
            if (uiView == null || uiSequence == null) return (false, "no view/sequence");
            if (EngineCore.IsInPlayMode) EngineCore.ExitPlayMode();

            List<bool> changes = [];
            void OnPause(bool paused) => changes.Add(paused);
            EngineCore.PauseChanged += OnPause;
            try
            {
                uiView.SetPlayheadForTest(1f);
                uiView.TogglePlayModeForTest();
                Pump();
                if (!EngineCore.IsInPlayMode) return (false, "play mode did not start");

                uiView.TogglePauseForTest();
                Pump();
                if (!EngineCore.IsPaused) return (false, "the Pause button did not pause the engine");
                if (!changes.Contains(true)) return (false, "pausing did not raise PauseChanged");

                uiView.TogglePauseForTest();
                Pump();
                if (EngineCore.IsPaused) return (false, "the Pause button did not resume the engine");
                if (!changes.Contains(false)) return (false, "resuming did not raise PauseChanged");
            }
            finally
            {
                EngineCore.PauseChanged -= OnPause;
                if (EngineCore.IsInPlayMode) EngineCore.ExitPlayMode();
                Pump();
                uiView.SetPlayheadForTest(1f);
            }
            return (true, null);
        }

        private static (bool, string?) UiMainAdvanceFrameStepsAnimation()
        {
            if (uiView == null || uiSequence == null || uiWorld == null) return (false, "no view/sequence");
            if (EngineCore.IsInPlayMode) EngineCore.ExitPlayMode();

            try
            {
                uiView.SetPlayheadForTest(1f);
                uiView.TogglePlayModeForTest();
                Pump();
                if (!EngineCore.IsInPlayMode) return (false, "play mode did not start");

                uiView.TogglePauseForTest();
                Pump();
                if (!EngineCore.IsPaused) return (false, "the engine did not pause");

                float before = uiSequence.Playhead;
                bool ran = EngineCore.RunFrame(step: true);
                if (!ran) return (false, "RunFrame(step:true) reported no frame");

                float expected = Math.Min(before + uiSequence.FrameDuration, uiSequence.Duration);
                if (Math.Abs(uiSequence.Playhead - expected) > 0.002f)
                    return (false, $"advance frame moved the playhead to {uiSequence.Playhead:0.###}, expected {expected:0.###}");

                // The frame the engine stepped must also apply the sequence pose, exactly like
                // the animation window's own step button.
                Transform mover = uiWorld.GetComponent<Transform>(uiMoverId)!;
                // The Mover track keys position.x from 0 at t=0 to 4 at t=4, so the sampled
                // value is the time itself.
                float expectedX = expected;
                if (Math.Abs(mover.position.x - expectedX) > 0.05f)
                    return (false, $"advanced pose x was {mover.position.x:0.###}, expected about {expectedX:0.###}");
            }
            finally
            {
                if (EngineCore.IsInPlayMode) EngineCore.ExitPlayMode();
                Pump();
                uiView.SetPlayheadForTest(1f);
            }
            return (true, null);
        }

        private static (bool, string?) UiTransformDragRecordKeepsMovedPose()
        {
            if (uiView == null || uiWorld == null || uiSequence == null)
                return (false, "no view/world/sequence");
            if (EngineCore.IsInPlayMode) EngineCore.ExitPlayMode();

            uiView.SetPlayheadForTest(2f);
            Pump();
            Transform mover = uiWorld.GetComponent<Transform>(uiMoverId)!;
            if (!Near(mover.position.x, 2f, 0.05f, "pre-drag preview position.x").Item1)
                return (false, $"pre-drag preview position.x was {mover.position.x:0.###}");

            AnimationSequence sequence = AnimationWorkspace.Active!;
            AnimationClip clip = sequence.Tracks[0].Clips[0];
            AnimationProperty position = clip.Properties.First(property => property.FieldName == nameof(Transform.position));
            AnimationChannel channel = position.Channels.First(candidate => candidate.Index == 0);
            int keysBefore = channel.Curve.Length;

            AnimationRecordService.SetRecording(true);
            Selection.SelectEntity(uiMoverId, uiWorld);
            float3 oldPosition = mover.position;
            float4 rotation = mover.rotation;
            float3 scaling = mover.scaling;
            float3 newPosition = new(oldPosition.x + 10f, oldPosition.y, oldPosition.z);
            mover.position = newPosition;

            // The handle system's drag-release commit raises UndoStateRestored before it
            // records the new pose; a preview refresh in that gap would overwrite the drag.
            DivisionEngine.Editor.Systems.HandleInteractionSystem.CommitTransformEdit(
                uiWorld, uiMoverId, oldPosition, rotation, scaling);
            AnimationRecordService.SetRecording(false);
            Pump();

            Transform live = uiWorld.GetComponent<Transform>(uiMoverId)!;
            if (!Near(live.position.x, newPosition.x, 0.01f, "recorded drag position.x").Item1)
                return (false, $"the drag snapped back to position.x={live.position.x:0.###}, " +
                               $"expected {newPosition.x:0.###}");

            AnimationClip liveClip = sequence.Tracks[0].Clips[0];
            AnimationProperty? livePosition = liveClip.Properties.FirstOrDefault(
                property => property.FieldName == nameof(Transform.position));
            AnimationChannel? liveX = livePosition?.Channels.FirstOrDefault(candidate => candidate.Index == 0);
            if (liveX == null) return (false, "the recorded position channel disappeared");
            if (liveX.Curve.Length != keysBefore + 1)
                return (false, $"expected {keysBefore + 1} keys after recording, found {liveX.Curve.Length}");
            float keyed = liveX.Curve.Evaluate(liveClip.ToLocalTime(2f));
            if (!Near(keyed, newPosition.x, 0.01f, "keyed position.x").Item1)
                return (false, $"the new key holds {keyed:0.###}, expected {newPosition.x:0.###}");
            return (true, null);
        }

        private static (bool, string?) UiScrubbingAndPlayApplyRecordedDrag()
        {
            if (uiView == null || uiWorld == null || uiSequence == null)
                return (false, "no view/world/sequence");
            if (EngineCore.IsInPlayMode) EngineCore.ExitPlayMode();

            AnimationSequence sequence = AnimationWorkspace.Active!;
            AnimationClip clip = sequence.Tracks[0].Clips[0];
            AnimationProperty position = clip.Properties.First(property => property.FieldName == nameof(Transform.position));
            AnimationChannel channel = position.Channels.First(candidate => candidate.Index == 0);

            // The recorded key at 2 s holds the moved pose. Scrubbing away from that key
            // has to sample it rather than leaving the viewport frozen at the last value.
            uiView.SetPlayheadForTest(3f);
            Pump();
            float expectedScrub = channel.Curve.Evaluate(clip.ToLocalTime(3f));
            Transform scrubbed = uiWorld.GetComponent<Transform>(uiMoverId)!;
            if (!Near(scrubbed.position.x, expectedScrub, 0.05f, "scrubbed position.x").Item1)
                return (false, $"scrubbed position.x={scrubbed.position.x:0.###}, expected {expectedScrub:0.###}");

            uiView.SetPlayheadForTest(0f);
            Pump();
            float expectedPlayback = channel.Curve.Evaluate(clip.ToLocalTime(0.05f));
            System.Reflection.FieldInfo? deltaField = typeof(DivisionEngine.Rendering.RenderPipeline).GetField(
                "<DeltaTime>k__BackingField",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            if (deltaField == null) return (false, "could not find RenderPipeline.DeltaTime");
            object? previousDelta = deltaField.GetValue(null);

            try
            {
                deltaField.SetValue(null, 0.05d);
                uiView.TogglePlayModeForTest();
                Pump();
                if (!EngineCore.IsInPlayMode) return (false, "play mode did not start");
                if (!EngineCore.RunFrame()) return (false, "a normal play frame did not run");
                Pump();

                if (!Near(sequence.Playhead, 0.05f, 0.001f, "playback playhead").Item1)
                    return (false, $"playback playhead was {sequence.Playhead:0.###}, expected 0.05");
                Transform played = uiWorld.GetComponent<Transform>(uiMoverId)!;
                if (!Near(played.position.x, expectedPlayback, 0.05f, "played position.x").Item1)
                    return (false, $"played position.x={played.position.x:0.###}, expected {expectedPlayback:0.###}");
            }
            finally
            {
                deltaField.SetValue(null, previousDelta);
                if (EngineCore.IsInPlayMode) EngineCore.ExitPlayMode();
                Pump();
                uiView.SetPlayheadForTest(1f);
            }
            return (true, null);
        }

        private static (bool, string?) UiCurvesPaneShowsChannel()
        {
            if (uiView == null || uiSequence == null) return (false, "no view/sequence");
            AnimationClip clip = uiSequence.Tracks[0].Clips[0];
            uiView.SelectClipForTest(clip);
            AnimationProperty property = clip.Properties[0];
            uiView.ShowCurvesForTest(property, property.Channels[0]);
            Pump();
            if (!uiView.CurvesPaneVisible) return (false, "the Curves pane is not visible");
            if (uiView.CurveEditor.Bounds.Width < 100 || uiView.CurveEditor.Bounds.Height < 60)
                return (false, $"the curve editor did not lay out: {uiView.CurveEditor.Bounds.Width:0}x{uiView.CurveEditor.Bounds.Height:0}");
            if (uiView.CurveEditor.Curve.Length < 1)
                return (false, "the curve editor did not receive the channel's keys");
            RenderUi(1280, 560, Path.Combine(artifactDirectory, "animation-curves.png"));
            return (true, null);
        }

        private static (bool, string?) UiDopeSheetPaneLaysOut()
        {
            if (uiView == null || uiSequence == null) return (false, "no view/sequence");
            AnimationClip clip = uiSequence.Tracks[0].Clips[0];
            uiView.SelectClipForTest(clip);
            uiView.ShowDopeSheetForTest();
            Pump();
            if (uiView.DopeSheet.Bounds.Width < 100 || uiView.DopeSheet.Bounds.Height < 40)
                return (false, $"the dope sheet did not lay out: {uiView.DopeSheet.Bounds.Width:0}x{uiView.DopeSheet.Bounds.Height:0}");
            RenderUi(1280, 560, Path.Combine(artifactDirectory, "animation-dope-sheet.png"));
            return (true, null);
        }

        private static (bool, string?) UiAddTrackFromSelection()
        {
            if (uiView == null || uiWorld == null || uiSequence == null) return (false, "no view");
            uint propId = 0;
            foreach (uint entity in uiWorld.GetEntityIds())
                if (uiWorld.TryGetEntityName(entity) == "Prop") propId = entity;
            if (propId == 0) return (false, "the Prop entity is missing");
            Selection.SelectEntity(propId, uiWorld);
            int before = uiSequence.Tracks.Count;
            AnimationTrack? track = uiView.Timeline.AddTrackFromSelectedEntity();
            Pump();
            if (track == null || uiSequence.Tracks.Count != before + 1)
                return (false, "the timeline did not add a track from the selection");
            if (track.BoundEntityId != propId) return (false, "the new track bound the wrong entity");
            return (true, null);
        }

        private static (bool, string?) UiRendersArtifacts()
        {
            if (uiView == null) return (false, "no view");
            string path = Path.Combine(artifactDirectory, "animation-timeline.png");
            RenderUi(1280, 560, path);
            if (!File.Exists(path)) return (false, "the screenshot was not written");

            byte[] png = File.ReadAllBytes(path);
            if (png.Length < 8192) return (false, $"the screenshot is only {png.Length} bytes");
            using SKBitmap? bitmap = SKBitmap.Decode(png);
            if (bitmap == null) return (false, "the screenshot did not decode");

            HashSet<uint> colors = [];
            for (int y = 0; y < bitmap.Height; y += 6)
                for (int x = 0; x < bitmap.Width; x += 6)
                    colors.Add((uint)bitmap.GetPixel(x, y));
            if (colors.Count < 40)
                return (false, $"the screenshot only used {colors.Count} distinct colours");
            Console.WriteLine($"        wrote {path} ({png.Length / 1024} KB, {colors.Count} colours)");
            return (true, null);
        }

        private static (bool, string?) UiSequenceDeleteFlow()
        {
            if (uiView == null || uiWindow == null || uiSequence == null)
                return (false, "no view/window/sequence");
            if (EngineCore.IsInPlayMode) EngineCore.ExitPlayMode();

            AnimationSequence toDelete = uiSequence;
            ContextMenu? menu = uiView.OpenSequenceActionsForTest();
            Pump();
            if (menu == null) return (false, "the sequence actions menu was not created");
            if (!menu.IsOpen) return (false, "the sequence actions menu did not open");
            if (!ReferenceEquals(menu.PlacementTarget, uiView.SequenceActionsButton))
                return (false, "the sequence actions menu is not anchored to its toolbar button");

            MenuItem? deleteItem = menu.Items.OfType<MenuItem>().FirstOrDefault(item =>
                item.Header is Control header && FindVisual<TextBlock>(header)?.Text == "Delete Sequence");
            if (deleteItem == null) return (false, "the menu has no Delete Sequence item");

            deleteItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Pump();
            menu.Close();
            Pump();

            Window? dialog = uiWindow.OwnedWindows.FirstOrDefault();
            if (dialog == null) return (false, "Delete Sequence did not open its confirmation dialog");
            Button? yes = dialog.GetVisualDescendants().OfType<Button>().FirstOrDefault(button =>
                button.Content is string text && text == "Yes");
            if (yes == null) return (false, "the delete confirmation dialog has no Yes button");
            yes.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            for (int i = 0; i < 4; i++) Pump();

            if (AnimationWorkspace.Sequences.Contains(toDelete))
                return (false, "Delete Sequence left the sequence in the workspace");
            if (uiView.Sequence == null || ReferenceEquals(uiView.Sequence, toDelete))
                return (false, "the animation window did not bind a surviving sequence");
            if (!ReferenceEquals(AnimationWorkspace.Active, uiView.Sequence))
                return (false, "the surviving sequence is not the workspace's active sequence");
            return (true, null);
        }

        private static (bool, string?) UiDataTemplateBuildsWindow()
        {
            Window? templateWindow = null;
            try
            {
                ContentControl host = new() { Content = new ViewModels.AnimationWindowViewModel() };
                templateWindow = new Window
                {
                    Width = 900,
                    Height = 360,
                    Content = host,
                    ShowInTaskbar = false,
                    ShowActivated = false,
                    WindowDecorations = WindowDecorations.None,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Position = new PixelPoint(-20000, -20000),
                };
                templateWindow.Show();
                Pump();
                AnimationWindow? built = FindVisual<AnimationWindow>(host);
                return built == null
                    ? (false, "the application data template did not produce an AnimationWindow")
                    : (true, null);
            }
            finally
            {
                templateWindow?.Close();
                Pump();
            }
        }

        private static T? FindVisual<T>(Visual root) where T : Visual
        {
            if (root is T match) return match;
            foreach (Visual child in root.GetVisualChildren())
            {
                T? found = FindVisual<T>(child);
                if (found != null) return found;
            }
            return null;
        }

        private static void RenderUi(double width, double height, string path)
        {
            LayoutUi(width, height);
            using RenderTargetBitmap bitmap = new(
                new PixelSize((int)Math.Ceiling(width), (int)Math.Ceiling(height)),
                new Avalonia.Vector(96, 96));
            bitmap.Render(uiHost!);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            using FileStream stream = File.Create(path);
            bitmap.Save(stream, PngBitmapEncoderOptions.Default);
            Pump();
        }

        private static (World World, uint Entity, Transform Transform) CreateMover()
        {
            World world = new($"AnimationTest_{Guid.NewGuid():N}");
            uint entity = world.CreateTransformEntity("Mover");
            Transform transform = world.GetComponent<Transform>(entity)!;
            transform.position = new float3(0f, 0f, 0f);
            return (world, entity, transform);
        }

        private static AnimationSequence BuildPositionSequence(uint entity, Transform transform,
            float firstTime, float secondTime, float3 firstValue, float3 secondValue)
        {
            AnimationSequence sequence = new("Position") { Duration = 6f };
            AnimationTrack track = sequence.AddTrack("Mover", entity);
            AnimationClip clip = track.AddClip(0f, 6f);
            AnimatableField position = AnimationFieldCatalog.FindField(typeof(Transform), nameof(Transform.position))!;

            transform.position = firstValue;
            AnimationBinder.KeyField(clip, position, transform, firstTime);
            transform.position = secondValue;
            AnimationBinder.KeyField(clip, position, transform, secondTime);
            return sequence;
        }

        private static void Check(string name, Func<(bool Success, string? Detail)> test)
        {
            try
            {
                (bool success, string? detail) = test();
                if (success)
                {
                    passed++;
                    Console.WriteLine($"  PASS  {name}");
                }
                else
                {
                    failed++;
                    Console.WriteLine($"  FAIL  {name}: {detail ?? "no detail"}");
                }
            }
            catch (Exception ex)
            {
                failed++;
                Console.WriteLine($"  FAIL  {name}: {ex.GetType().Name}: {ex.Message}");
            }
        }

        private static (bool, string?) Near(float actual, float expected, float tolerance = 1e-4f,
            string? label = null)
        {
            if (Math.Abs(actual - expected) <= tolerance) return (true, null);
            return (false, $"{label ?? "value"} was {actual:G9}, expected {expected:G9}");
        }

        private static bool HasFlag(string[] args, string flag) =>
            Array.Exists(args, argument => string.Equals(argument, flag, StringComparison.OrdinalIgnoreCase));

        private static string GetString(string[] args, string name, string fallback)
        {
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
                    return args[i + 1];
            }
            return fallback;
        }

        /// <summary>Probe component covering every supported field shape and some ignored ones.</summary>
        private sealed class AnimationTestProbe : IComponent
        {
            public float speed = 1f;
            public int count = 2;
            [Range(0f, 10f)] private int secretScale = 2;
            public float3 direction = new(0f, 0f, 1f);
            [Rotation(true)] public float4 rotation = Quaternion.Identity;
            [Color] public float4 tint = new(1f, 1f, 1f, 1f);
            public bool enabled = true;

            [HideInEditor] public float hiddenFloat = 42f;
            public Curve ignoredCurve = Curve.Linear(0f, 0f, 1f, 1f);
            public string ignoredText = "not animatable";

            public IComponent Clone() => new AnimationTestProbe
            {
                speed = speed,
                count = count,
                secretScale = secretScale,
                direction = direction,
                rotation = rotation,
                tint = tint,
                enabled = enabled,
                hiddenFloat = hiddenFloat,
                ignoredCurve = ignoredCurve.Clone(),
                ignoredText = ignoredText,
            };
        }
    }
}
