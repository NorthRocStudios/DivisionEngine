//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Animations;
using DivisionEngine.Components;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Auto-key support: when record mode is on, a component field edited anywhere in the
    /// editor writes a key at the animation window's playhead.
    /// </summary>
    /// <remarks>
    /// The Properties window and the transform handles call the two <c>On...</c> entry points
    /// after they have applied an edit, which keeps this service out of every individual field
    /// editor. Recording keys every channel of the edited field (Unity-style), creating a clip
    /// when the playhead is outside any existing clip on the bound track.
    /// </remarks>
    public static class AnimationRecordService
    {
        /// <summary>Clip length created when recording starts outside an existing clip.</summary>
        public const float NewRecordingClipLength = 2f;

        private static AnimationSequence? sequence;
        private static World? world;
        private static AnimationEditSession? editSession;
        private static Func<float>? playheadProvider;
        private static bool recording;
        private static int previewRefreshSuspensions;

        /// <summary>True when auto-key is armed.</summary>
        public static bool IsRecording => recording && sequence != null;

        /// <summary>
        /// True while a recorded scene edit is committing its undo entry. The animation
        /// preview must not re-apply the old curve in that window: the new transform has
        /// not been keyed yet, so refreshing would snap the object back before
        /// <see cref="OnTransformEdited"/> can record where the artist moved it.
        /// </summary>
        public static bool IsPreviewRefreshSuspended => previewRefreshSuspensions > 0;

        /// <summary>Sequence being recorded into.</summary>
        public static AnimationSequence? Sequence => sequence;

        /// <summary>Raised when record mode is turned on or off.</summary>
        public static event Action? RecordingChanged;

        /// <summary>Raised after a field edit wrote keys, so the window can redraw.</summary>
        public static event Action? FieldRecorded;

        /// <summary>
        /// Points recording at the workspace's active sequence and playhead. Called by
        /// <see cref="AnimationWorkspace"/> when the active sequence or its world changes, and
        /// with null when the project closes. The armed/disarmed state survives a non-null
        /// reconfigure, so hiding the Animation tab does not turn auto-key off.
        /// </summary>
        /// <param name="target">Sequence to record into, or null.</param>
        /// <param name="targetWorld">World the sequence animates.</param>
        /// <param name="playhead">Reads the current playhead time in seconds.</param>
        public static void Configure(AnimationSequence? target, World? targetWorld, Func<float>? playhead)
        {
            sequence = target;
            world = targetWorld;
            editSession = target == null ? null : new AnimationEditSession(target);
            playheadProvider = playhead;
            if (target == null) SetRecording(false);
        }

        /// <summary>Turns auto-key on or off.</summary>
        /// <param name="on">True to record field edits.</param>
        public static void SetRecording(bool on)
        {
            bool next = on && sequence != null;
            if (recording == next) return;
            recording = next;
            RecordingChanged?.Invoke();
        }

        /// <summary>
        /// Defers the animation preview's undo-state refresh until after a scene edit has
        /// been keyed. Dispose the scope before calling <see cref="OnTransformEdited"/> so
        /// the sequence command raised while keying can refresh the pose normally.
        /// </summary>
        public static IDisposable SuspendPreviewRefresh()
        {
            previewRefreshSuspensions++;
            return new PreviewRefreshSuspension();
        }

        /// <summary>
        /// Called by the Properties window after a field edit was applied. Keys the field's
        /// channels on every unlocked track bound to the entity.
        /// </summary>
        /// <param name="ownerWorld">World the edit happened in.</param>
        /// <param name="entityId">Edited entity.</param>
        /// <param name="component">Edited component.</param>
        /// <param name="field">Edited field.</param>
        /// <param name="newValue">Value the field now holds.</param>
        /// <returns>True when at least one key was written.</returns>
        public static bool OnFieldEdited(World? ownerWorld, uint entityId, IComponent component,
            FieldInfo field, object? newValue)
        {
            if (!IsRecording || sequence == null) return false;
            World? targetWorld = ResolveRecordingWorld();
            if (ownerWorld != null && targetWorld != null && !ReferenceEquals(ownerWorld, targetWorld)) return false;
            if (targetWorld == null || !targetWorld.EntityExists(entityId)) return false;

            AnimatableField? animatable = AnimationFieldCatalog.FindField(component.GetType(), field.Name);
            if (animatable == null) return false;

            List<AnimationTrack> tracks = [.. sequence.TracksBoundTo(entityId).Where(track => !track.Muted && !track.Locked && track.Kind == AnimationTrackKind.Animation)];
            if (tracks.Count == 0) return false;

            return KeyFields(tracks, animatable, component, "Record key");
        }

        /// <summary>
        /// Called after a transform handle drag finished. Keys position, rotation and scale on
        /// every track bound to the entity.
        /// </summary>
        /// <param name="ownerWorld">World the edit happened in.</param>
        /// <param name="entityId">Edited entity.</param>
        /// <returns>True when at least one key was written.</returns>
        public static bool OnTransformEdited(World? ownerWorld, uint entityId)
        {
            if (!IsRecording || sequence == null) return false;
            World? targetWorld = ResolveRecordingWorld();
            if (ownerWorld != null && targetWorld != null && !ReferenceEquals(ownerWorld, targetWorld)) return false;
            if (targetWorld == null || !targetWorld.EntityExists(entityId)) return false;
            Transform? transform = targetWorld.GetComponent<Transform>(entityId);
            if (transform == null) return false;

            List<AnimationTrack> tracks = [.. sequence.TracksBoundTo(entityId).Where(track => !track.Muted && !track.Locked && track.Kind == AnimationTrackKind.Animation)];
            if (tracks.Count == 0) return false;

            bool keyed = false;
            foreach (string fieldName in new[]
                     {
                         nameof(Transform.position), nameof(Transform.rotation), nameof(Transform.scaling),
                     })
            {
                AnimatableField? field = AnimationFieldCatalog.FindField(typeof(Transform), fieldName);
                if (field == null) continue;
                keyed |= KeyFields(tracks, field, transform, "Record transform");
            }
            return keyed;
        }

        /// <summary>
        /// Keys the current value of one catalog field on every supplied track, creating a
        /// clip at the playhead when a track has none there. Runs as one undo entry.
        /// </summary>
        /// <param name="tracks">Tracks to key, already filtered for mute/lock.</param>
        /// <param name="field">Field to key.</param>
        /// <param name="component">Component holding the value to key.</param>
        /// <param name="description">Undo description.</param>
        /// <returns>True when at least one key was written.</returns>
        public static bool KeyFields(IReadOnlyList<AnimationTrack> tracks, AnimatableField field,
            IComponent component, string description)
        {
            if (sequence == null || tracks.Count == 0) return false;
            float time = playheadProvider?.Invoke() ?? sequence.Playhead;
            editSession ??= new AnimationEditSession(sequence);
            editSession.Begin();

            bool keyed = false;
            foreach (AnimationTrack track in tracks)
            {
                if (track.Muted || track.Locked) continue;
                AnimationClip? clip = track.ClipAtTime(time);
                clip ??= CreateRecordingClip(track, time);
                if (clip == null) continue;
                keyed |= AnimationBinder.KeyField(clip, field, component, time);
            }

            if (!keyed)
            {
                editSession.Cancel();
                return false;
            }

            // Mark this as accompanying the scene edit that triggered it: UndoManager keeps
            // the scene field mergeable and does not treat new keys as an undo/redo restore.
            editSession.Commit(description, autoKeyCommit: true);
            FieldRecorded?.Invoke();
            return true;
        }

        /// <summary>
        /// Creates a clip at the playhead covering the gap up to the next clip, capped at
        /// <see cref="NewRecordingClipLength"/>.
        /// </summary>
        /// <param name="track">Track to add a clip to.</param>
        /// <param name="time">Sequence time where recording started.</param>
        /// <returns>The new clip, or null when there is no room.</returns>
        private static AnimationClip? CreateRecordingClip(AnimationTrack track, float time)
        {
            if (sequence == null) return null;
            float start = sequence.SnapToFrame(time);
            float length = Math.Min(NewRecordingClipLength, sequence.Duration - start);

            float nextStart = float.MaxValue;
            foreach (AnimationClip existing in track.Clips)
                if (existing.Start > start) nextStart = Math.Min(nextStart, existing.Start);
            if (nextStart < float.MaxValue) length = Math.Min(length, nextStart - start);

            if (length < sequence.FrameDuration) return null;
            return track.AddClip(start, length, $"Recorded {track.Clips.Count + 1}");
        }

        private static World? ResolveRecordingWorld()
        {
            if (world != null && WorldManager.IsWorldLoaded(world)) return world;
            world = sequence == null ? null : AnimationBinder.ResolveWorld(sequence);
            return world;
        }

        private sealed class PreviewRefreshSuspension : IDisposable
        {
            private bool disposed;

            public void Dispose()
            {
                if (disposed) return;
                disposed = true;
                previewRefreshSuspensions--;
            }
        }
    }
}
