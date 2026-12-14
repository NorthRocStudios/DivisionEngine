//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.MathUtilities;
using System.Reflection;
using Math = System.Math;

namespace DivisionEngine.Animations
{
    /// <summary>
    /// Receives a callback for every component field the binder is about to overwrite. The
    /// editor preview uses it to remember the scene's pre-animation values so scrubbing can
    /// be undone; tests use it to observe exactly what a sequence writes.
    /// </summary>
    public interface IAnimationWriteObserver
    {
        /// <summary>Called before a field is overwritten with an animated value.</summary>
        /// <param name="world">World that owns the component.</param>
        /// <param name="entityId">Entity that owns the component.</param>
        /// <param name="component">Component about to be written.</param>
        /// <param name="field">Field about to be written.</param>
        /// <param name="previousValue">Value before the write.</param>
        void OnFieldWriting(World world, uint entityId, IComponent component, FieldInfo field,
            object? previousValue);
    }

    /// <summary>What one <see cref="AnimationBinder.Apply"/> call did, for tests and status lines.</summary>
    public sealed class AnimationApplyResult
    {
        /// <summary>Clips that covered the sampled time and were applied.</summary>
        public int ClipsApplied { get; internal set; }

        /// <summary>Properties (component fields) with at least one sampled channel.</summary>
        public int PropertiesApplied { get; internal set; }

        /// <summary>Component fields actually written.</summary>
        public int FieldsWritten { get; internal set; }

        /// <summary>Tracks skipped because their bound entity or component is missing.</summary>
        public int MissingBindings { get; internal set; }

        /// <summary>Creates an empty result.</summary>
        public AnimationApplyResult()
        {
        }

        /// <inheritdoc />
        public override string ToString() =>
            $"{ClipsApplied} clip(s), {PropertiesApplied} property(ies), {FieldsWritten} field(s) written" +
            (MissingBindings == 0 ? string.Empty : $", {MissingBindings} missing binding(s)");
    }

    /// <summary>
    /// Maps a sequence's tracks, clips and channel curves onto live world components, and
    /// provides the keying operations the animation window uses to author channels.
    /// </summary>
    public static class AnimationBinder
    {
        /// <summary>
        /// Resolves the world a sequence animates. A sequence saved against a specific world
        /// file resolves by relative path; otherwise the current world is used.
        /// </summary>
        /// <param name="sequence">Sequence to resolve a world for.</param>
        /// <returns>The loaded world, or null when it is not open.</returns>
        public static World? ResolveWorld(AnimationSequence sequence)
        {
            ArgumentNullException.ThrowIfNull(sequence);
            if (!string.IsNullOrWhiteSpace(sequence.WorldRelativePath))
            {
                World? bound = WorldManager.FindLoadedWorld(null, sequence.WorldRelativePath!);
                if (bound != null) return bound;
            }
            return WorldManager.CurrentWorld;
        }

        /// <summary>
        /// Applies every active clip of a sequence at a time. Tracks apply in order, so a later
        /// track's clip wins when two tracks animate the same component field.
        /// </summary>
        /// <param name="world">World to write into.</param>
        /// <param name="sequence">Sequence to sample.</param>
        /// <param name="time">Sequence time in seconds.</param>
        /// <param name="observer">Optional write observer.</param>
        /// <returns>Counts describing what was applied.</returns>
        public static AnimationApplyResult Apply(World world, AnimationSequence sequence, float time,
            IAnimationWriteObserver? observer = null)
        {
            ArgumentNullException.ThrowIfNull(world);
            ArgumentNullException.ThrowIfNull(sequence);

            AnimationApplyResult result = new();
            if (sequence.Tracks.Count == 0) return result;

            float sampleTime = Math.Clamp(time, 0f, Math.Max(sequence.Duration, sequence.FrameDuration));
            foreach (AnimationTrack track in sequence.Tracks)
            {
                if (track.Muted || track.Kind != AnimationTrackKind.Animation) continue;
                if (track.BoundEntityId is not { } entityId || !world.EntityExists(entityId)) continue;

                AnimationClip? clip = track.ClipAtTime(sampleTime);
                if (clip == null) continue;

                float localTime = clip.ToLocalTime(sampleTime);
                bool clipApplied = false;
                foreach (AnimationProperty property in clip.Properties)
                {
                    if (!property.HasKeys) continue;
                    if (TryWriteProperty(world, entityId, clip, property, localTime, observer, result))
                        clipApplied = true;
                }
                if (clipApplied) result.ClipsApplied++;
            }
            return result;
        }

        /// <summary>
        /// Evaluates one clip's properties into a world without touching tracks. Split out so
        /// frame-render/export code can reuse the exact same application path later.
        /// </summary>
        /// <param name="world">World to write into.</param>
        /// <param name="track">Track that owns the clip and binding.</param>
        /// <param name="clip">Clip to evaluate.</param>
        /// <param name="sequenceTime">Sequence time inside the clip.</param>
        /// <param name="observer">Optional write observer.</param>
        public static AnimationApplyResult ApplyClip(World world, AnimationTrack track, AnimationClip clip,
            float sequenceTime, IAnimationWriteObserver? observer = null)
        {
            AnimationApplyResult result = new();
            if (track.BoundEntityId is not { } entityId || !world.EntityExists(entityId)) return result;
            float localTime = clip.ToLocalTime(sequenceTime);
            bool applied = false;
            foreach (AnimationProperty property in clip.Properties)
            {
                if (!property.HasKeys) continue;
                if (TryWriteProperty(world, entityId, clip, property, localTime, observer, result))
                    applied = true;
            }
            if (applied) result.ClipsApplied = 1;
            return result;
        }

        /// <summary>
        /// Resolves every component field a sequence can write, in apply order. Used by the
        /// editor preview to snapshot the scene before animation is applied.
        /// </summary>
        /// <param name="sequence">Sequence to inspect.</param>
        /// <param name="world">World the sequence targets.</param>
        /// <returns>Bindings in apply order; later entries overwrite earlier ones.</returns>
        public static IReadOnlyList<AnimationBinding> GetBindings(AnimationSequence sequence, World world)
        {
            List<AnimationBinding> bindings = [];
            foreach (AnimationTrack track in sequence.Tracks)
            {
                if (track.Muted || track.Kind != AnimationTrackKind.Animation) continue;
                if (track.BoundEntityId is not { } entityId || !world.EntityExists(entityId)) continue;

                foreach (AnimationClip clip in track.Clips)
                {
                    foreach (AnimationProperty property in clip.Properties)
                    {
                        if (!property.HasKeys) continue;
                        if (TryGetComponent(world, entityId, property, out IComponent? component) &&
                            component != null &&
                            TryGetField(property, out AnimatableField? field) &&
                            field != null)
                        {
                            bindings.Add(new AnimationBinding(entityId, component, field));
                        }
                    }
                }
            }
            return bindings;
        }

        /// <summary>Keys the current value of every channel of a component field at a sequence time.</summary>
        /// <param name="clip">Clip to key into.</param>
        /// <param name="field">Component field to key.</param>
        /// <param name="component">Live component holding the current value.</param>
        /// <param name="sequenceTime">Sequence time of the new key.</param>
        /// <param name="onlyChangedChannel">Optional channel index to key instead of every channel.</param>
        /// <returns>True when at least one key was added.</returns>
        public static bool KeyField(AnimationClip clip, AnimatableField field, IComponent component,
            float sequenceTime, int? onlyChangedChannel = null)
        {
            ArgumentNullException.ThrowIfNull(clip);
            ArgumentNullException.ThrowIfNull(field);
            ArgumentNullException.ThrowIfNull(component);

            AnimationProperty property = GetOrCreateProperty(clip, field);
            float localTime = clip.ToLocalTime(sequenceTime);
            bool keyed = false;

            foreach (AnimationChannel channel in property.Channels)
            {
                if (onlyChangedChannel is { } only && channel.Index != only) continue;
                float value = field.GetChannelValue(component, channel.Index);
                AddKey(channel.Curve, localTime, value);
                keyed = true;
            }
            return keyed;
        }

        /// <summary>Keys a property's sampled values at a sequence time.</summary>
        /// <param name="clip">Clip to key into.</param>
        /// <param name="property">Property to key.</param>
        /// <param name="component">Live component holding the current value.</param>
        /// <param name="sequenceTime">Sequence time of the new key.</param>
        public static bool KeyProperty(AnimationClip clip, AnimationProperty property, IComponent component,
            float sequenceTime)
        {
            Type? componentType = AnimationFieldCatalog.ResolveComponentType(property.ComponentType);
            if (componentType == null) return false;
            AnimatableField? field = AnimationFieldCatalog.FindField(componentType, property.FieldName);
            if (field == null) return false;

            float localTime = clip.ToLocalTime(sequenceTime);
            bool keyed = false;
            foreach (AnimationChannel channel in property.Channels)
            {
                AddKey(channel.Curve, localTime, field.GetChannelValue(component, channel.Index));
                keyed = true;
            }
            return keyed;
        }

        /// <summary>Sets or replaces one channel key.</summary>
        /// <param name="channel">Channel to key.</param>
        /// <param name="clip">Clip that owns the channel; converts sequence time to local time.</param>
        /// <param name="sequenceTime">Sequence time of the key.</param>
        /// <param name="value">Value to key.</param>
        public static void SetKey(AnimationChannel channel, AnimationClip clip, float sequenceTime, float value) =>
            AddKey(channel.Curve, clip.ToLocalTime(sequenceTime), value);

        /// <summary>
        /// Adds a key with automatic smoothing: the new key follows the average slope of its
        /// neighbours, and a zero-tangent neighbour is re-smoothed so the curve stays clean.
        /// </summary>
        /// <param name="curve">Curve to add the key to.</param>
        /// <param name="time">Local time of the key.</param>
        /// <param name="value">Value of the key.</param>
        /// <returns>Index of the new key.</returns>
        public static int AddKey(Curve curve, float time, float value)
        {
            int index = curve.AddKey(new CurveKey(time, value, 0f, 0f));
            SmoothKey(curve, index);
            if (index > 0) SmoothIfFlat(curve, index - 1);
            if (index < curve.Length - 1) SmoothIfFlat(curve, index + 1);
            return index;
        }

        /// <summary>Removes a key near a sequence time, if one exists.</summary>
        /// <param name="channel">Channel to edit.</param>
        /// <param name="clip">Clip that owns the channel.</param>
        /// <param name="sequenceTime">Sequence time of the key.</param>
        /// <param name="toleranceSeconds">How close a key must be to count.</param>
        /// <returns>True when a key was removed.</returns>
        public static bool RemoveKey(AnimationChannel channel, AnimationClip clip, float sequenceTime,
            float toleranceSeconds = 0.001f)
        {
            float localTime = clip.ToLocalTime(sequenceTime);
            int best = -1;
            float bestDistance = float.MaxValue;
            for (int i = 0; i < channel.Curve.Length; i++)
            {
                float distance = Math.Abs(channel.Curve[i].time - localTime);
                if (distance > toleranceSeconds || distance >= bestDistance) continue;
                best = i;
                bestDistance = distance;
            }
            if (best < 0) return false;
            channel.Curve.RemoveKey(best);
            return true;
        }

        /// <summary>Finds or creates the property that represents a field inside a clip.</summary>
        /// <param name="clip">Clip to edit.</param>
        /// <param name="field">Field to add.</param>
        /// <returns>The existing or new property.</returns>
        public static AnimationProperty GetOrCreateProperty(AnimationClip clip, AnimatableField field)
        {
            AnimationProperty? existing = clip.FindProperty(field.ComponentTypeName, field.FieldName);
            if (existing != null) return existing;

            AnimationProperty property = field.CreateProperty();
            clip.Properties.Add(property);
            return property;
        }

        /// <summary>Finds the live component a property writes to.</summary>
        /// <param name="world">World to search.</param>
        /// <param name="entityId">Entity that owns the component.</param>
        /// <param name="property">Property to resolve.</param>
        /// <param name="component">Resolved component on success.</param>
        public static bool TryGetComponent(World world, uint entityId, AnimationProperty property,
            out IComponent? component)
        {
            component = null;
            Type? componentType = AnimationFieldCatalog.ResolveComponentType(property.ComponentType);
            if (componentType == null) return false;
            component = world.GetComponent(entityId, componentType);
            return component != null;
        }

        /// <summary>Resolves the catalog definition a property refers to.</summary>
        /// <param name="property">Property to resolve.</param>
        /// <param name="field">Catalog field on success.</param>
        public static bool TryGetField(AnimationProperty property, out AnimatableField? field)
        {
            field = null;
            Type? componentType = AnimationFieldCatalog.ResolveComponentType(property.ComponentType);
            if (componentType == null) return false;
            field = AnimationFieldCatalog.FindField(componentType, property.FieldName);
            return field != null;
        }

        /// <summary>Samples every enabled channel of a property at a local time.</summary>
        /// <param name="property">Property to sample.</param>
        /// <param name="localTime">Clip-local time in seconds.</param>
        /// <returns>Per-channel samples, or null when no channel owns keys.</returns>
        public static float?[]? SampleChannels(AnimationProperty property, float localTime)
        {
            bool hasKeys = false;
            float?[] samples = new float?[Math.Max(4, property.Channels.Count)];
            foreach (AnimationChannel channel in property.Channels)
            {
                if (!channel.Enabled || channel.Curve.Length == 0) continue;
                if (channel.Index < 0 || channel.Index >= samples.Length) continue;
                samples[channel.Index] = channel.Curve.Evaluate(localTime);
                hasKeys = true;
            }
            return hasKeys ? samples : null;
        }

        private static bool TryWriteProperty(World world, uint entityId, AnimationClip clip,
            AnimationProperty property, float localTime, IAnimationWriteObserver? observer,
            AnimationApplyResult result)
        {
            float?[]? samples = SampleChannels(property, localTime);
            if (samples == null) return false;

            if (!TryGetComponent(world, entityId, property, out IComponent? component) || component == null)
            {
                result.MissingBindings++;
                return false;
            }
            if (!TryGetField(property, out AnimatableField? field) || field == null)
            {
                result.MissingBindings++;
                return false;
            }

            object? previous = field.GetValue(component);
            observer?.OnFieldWriting(world, entityId, component, field.Field, previous);
            field.SetChannelValues(component, samples);
            result.PropertiesApplied++;
            result.FieldsWritten++;
            return true;
        }

        private static void SmoothKey(Curve curve, int index)
        {
            if (index < 0 || index >= curve.Length) return;
            curve.SmoothTangents(index, 1f);
        }

        private static void SmoothIfFlat(Curve curve, int index)
        {
            if (index < 0 || index >= curve.Length) return;
            CurveKey key = curve[index];
            if (MathF.Abs(key.inTangent) > 1e-6f || MathF.Abs(key.outTangent) > 1e-6f) return;
            curve.SmoothTangents(index, 1f);
        }
    }

    /// <summary>
    /// One component field a sequence writes, resolved against a live world. A binding is
    /// what <see cref="AnimationBinder.GetBindings"/> returns for preview snapshots.
    /// </summary>
    /// <param name="EntityId">Entity that owns the component.</param>
    /// <param name="Component">Live component instance.</param>
    /// <param name="Field">Catalog definition of the written field.</param>
    public sealed record AnimationBinding(uint EntityId, IComponent Component, AnimatableField Field);
}
