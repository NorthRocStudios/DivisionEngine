//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using System.Text.Json.Serialization;

namespace DivisionEngine.Animations
{
    /// <summary>
    /// How a sequence names a kind's track. Only animation tracks exist today; the enum is
    /// the extension point for the video, audio and activation tracks the compositing and
    /// video-encoding work will add.
    /// </summary>
    public enum AnimationTrackKind
    {
        /// <summary>A track bound to one entity, holding clipped property animation.</summary>
        Animation = 0,
    }

    /// <summary>
    /// The shape of the value a sequence property animates. The kind decides how many
    /// channels a property owns and how its sampled values are written back to the component.
    /// </summary>
    public enum AnimationValueKind
    {
        /// <summary>A single floating point field.</summary>
        Float = 0,

        /// <summary>A single integer field.</summary>
        Integer = 1,

        /// <summary>A boolean field, sampled as 0 or 1 and quantized on apply.</summary>
        Boolean = 2,

        /// <summary>An enum field, sampled as its integer value.</summary>
        Enum = 3,

        /// <summary>A float2 field, split into X and Y channels.</summary>
        Vector2 = 4,

        /// <summary>A float3 field, split into X, Y and Z channels.</summary>
        Vector3 = 5,

        /// <summary>A float4 field, split into X, Y, Z and W channels.</summary>
        Vector4 = 6,

        /// <summary>
        /// A quaternion field marked [Rotation], animated through its Euler angles. Channels
        /// are X, Y and Z in the unit the inspector uses (degrees unless the attribute says
        /// otherwise) and the quaternion is rebuilt from the sampled angles on apply.
        /// </summary>
        EulerRotation = 7,

        /// <summary>A [Color] float4 field, split into R, G, B and (optionally) A channels.</summary>
        Color = 8,
    }

    /// <summary>
    /// How the sequence reports times in the editor: broadcast-style timecode, whole frames,
    /// or decimal seconds.
    /// </summary>
    public enum SequenceTimeDisplay
    {
        /// <summary><c>HH:MM:SS:FF</c> at the sequence frame rate.</summary>
        Timecode = 0,

        /// <summary>Whole frame numbers.</summary>
        Frames = 1,

        /// <summary>Decimal seconds.</summary>
        Seconds = 2,
    }

    /// <summary>
    /// A named timeline: a frame rate, a playable range, and a stack of tracks. A project can
    /// hold several sequences; the animation window edits one at a time.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Times are stored in seconds so a frame rate change does not move keys. The frame rate
    /// only decides snapping, frame stepping and timecode display.
    /// </para>
    /// <para>
    /// Sequences are plain data with no behaviour that touches a world, which keeps them
    /// serializable into the project file and testable headlessly. Applying a sequence to a
    /// live world is <see cref="AnimationBinder"/>'s job.
    /// </para>
    /// </remarks>
    public sealed class AnimationSequence
    {
        /// <summary>Default sequence length in seconds.</summary>
        public const float DefaultDuration = 10f;

        /// <summary>Default frame rate. Social video is usually 30 fps.</summary>
        public const float DefaultFramesPerSecond = 30f;

        /// <summary>Stable identifier used by project persistence and the window selection.</summary>
        public string Id { get; set; } = Guid.CreateVersion7().ToString();

        /// <summary>Name shown in the animation window's sequence picker.</summary>
        public string Name { get; set; } = "Sequence";

        /// <summary>
        /// Path of the world file this sequence animates, relative to the project folder.
        /// Null or empty means "whichever world is current when the sequence is opened";
        /// that fallback keeps sequences authored before a world was saved usable.
        /// </summary>
        public string? WorldRelativePath { get; set; }

        /// <summary>Frame rate used for snapping, stepping and timecode display.</summary>
        public float FramesPerSecond { get; set; } = DefaultFramesPerSecond;

        /// <summary>Total sequence length in seconds.</summary>
        public float Duration { get; set; } = DefaultDuration;

        /// <summary>Start of the playable range in seconds.</summary>
        public float InPoint { get; set; }

        /// <summary>End of the playable range in seconds.</summary>
        public float OutPoint { get; set; } = DefaultDuration;

        /// <summary>Whether playback wraps from <see cref="OutPoint"/> back to <see cref="InPoint"/>.</summary>
        public bool Loop { get; set; } = true;

        /// <summary>How the ruler and time readout format times.</summary>
        public SequenceTimeDisplay TimeDisplay { get; set; } = SequenceTimeDisplay.Timecode;

        /// <summary>Output width in pixels. Used by the render/encode work that follows this window.</summary>
        public int OutputWidth { get; set; } = 1920;

        /// <summary>Output height in pixels.</summary>
        public int OutputHeight { get; set; } = 1080;

        /// <summary>
        /// Editor playhead position in seconds. Persisted with the project so reopening the
        /// window returns to where the artist left off.
        /// </summary>
        public float Playhead { get; set; }

        /// <summary>Tracks in draw order: later tracks own the clips drawn on top.</summary>
        public List<AnimationTrack> Tracks { get; set; } = [];

        /// <summary>Ruler markers. Not editable in the first pass; persisted for later.</summary>
        public List<AnimationMarker> Markers { get; set; } = [];

        /// <summary>Length of one frame in seconds.</summary>
        [JsonIgnore]
        public float FrameDuration => FramesPerSecond > 0.001f ? 1f / FramesPerSecond : 1f / DefaultFramesPerSecond;

        /// <summary>Playhead clamped into the sequence's duration.</summary>
        [JsonIgnore]
        public float ClampedPlayhead => Math.Clamp(Playhead, 0f, Math.Max(Duration, FrameDuration));

        /// <summary>End of the last clip on any track, ignoring the playable range.</summary>
        [JsonIgnore]
        public float ContentEnd
        {
            get
            {
                float end = 0f;
                foreach (AnimationTrack track in Tracks)
                    end = Math.Max(end, track.ContentEnd);
                return end;
            }
        }

        /// <summary>Total frames in the sequence.</summary>
        [JsonIgnore]
        public int TotalFrames => Math.Max(1, (int)MathF.Round(Duration * FramesPerSecond));

        /// <summary>Current playhead as a whole frame number.</summary>
        [JsonIgnore]
        public int PlayheadFrame => Math.Max(0, (int)MathF.Round(ClampedPlayhead * FramesPerSecond));

        /// <summary>Creates an empty sequence with sensible defaults.</summary>
        public AnimationSequence()
        {
        }

        /// <summary>Creates an empty sequence with the given name.</summary>
        /// <param name="name">Sequence name.</param>
        public AnimationSequence(string name) => Name = name;

        /// <summary>Adds a track bound to an entity and returns it.</summary>
        /// <param name="name">Track name; null picks the entity name or a numbered default.</param>
        /// <param name="entityId">Entity the track animates, or null for an unbound track.</param>
        /// <param name="entityName">Cached entity name for the track header.</param>
        /// <returns>The new track.</returns>
        public AnimationTrack AddTrack(string? name, uint? entityId, string? entityName = null)
        {
            AnimationTrack track = new()
            {
                Kind = AnimationTrackKind.Animation,
                BoundEntityId = entityId,
                BoundEntityName = entityName,
                ColorIndex = NextColorIndex(),
                Name = string.IsNullOrWhiteSpace(name)
                    ? (string.IsNullOrWhiteSpace(entityName) ? $"Track {Tracks.Count + 1}" : entityName!)
                    : name!
            };
            track.Name = MakeUniqueTrackName(track.Name);
            Tracks.Add(track);
            return track;
        }

        /// <summary>Finds a track by its stable id.</summary>
        /// <param name="trackId">Track id to look up.</param>
        public AnimationTrack? FindTrack(string? trackId) =>
            trackId == null ? null : Tracks.FirstOrDefault(track => track.Id == trackId);

        /// <summary>Finds every track bound to an entity.</summary>
        /// <param name="entityId">Entity id to match.</param>
        public IEnumerable<AnimationTrack> TracksBoundTo(uint entityId) =>
            Tracks.Where(track => track.BoundEntityId == entityId);

        /// <summary>Returns the clip on a track that covers a time, or null.</summary>
        /// <param name="track">Track to search.</param>
        /// <param name="time">Sequence time in seconds.</param>
        public static AnimationClip? ClipAtTime(AnimationTrack track, float time) => track.ClipAtTime(time);

        /// <summary>Removes a track and its clips.</summary>
        /// <param name="track">Track to remove.</param>
        /// <returns>True when the track was present.</returns>
        public bool RemoveTrack(AnimationTrack track) => Tracks.Remove(track);

        /// <summary>Moves a track to a new index in draw order.</summary>
        /// <param name="track">Track to move.</param>
        /// <param name="targetIndex">New index, clamped into range.</param>
        public void MoveTrack(AnimationTrack track, int targetIndex)
        {
            int current = Tracks.IndexOf(track);
            if (current < 0) return;
            targetIndex = Math.Clamp(targetIndex, 0, Tracks.Count - 1);
            if (current == targetIndex) return;
            Tracks.RemoveAt(current);
            Tracks.Insert(targetIndex, track);
        }

        /// <summary>Makes a track name unique within this sequence.</summary>
        /// <param name="name">Desired name.</param>
        /// <returns>The desired name, or the first numbered variant that is free.</returns>
        public string MakeUniqueTrackName(string name)
        {
            string baseName = string.IsNullOrWhiteSpace(name) ? "Track" : name.Trim();
            HashSet<string> used = [.. Tracks.Select(track => track.Name)];
            if (!used.Contains(baseName)) return baseName;
            for (int suffix = 2; ; suffix++)
            {
                string candidate = $"{baseName} {suffix}";
                if (!used.Contains(candidate)) return candidate;
            }
        }

        /// <summary>Chooses a default track colour slot that is not already in use.</summary>
        /// <returns>A colour index, or the track count when all slots are taken.</returns>
        public int NextColorIndex()
        {
            HashSet<int> used = [.. Tracks.Select(track => track.ColorIndex)];
            for (int index = 0; index < 8; index++)
                if (!used.Contains(index)) return index;
            return Tracks.Count;
        }

        /// <summary>Sets the playhead, clamped to the sequence.</summary>
        /// <param name="time">New playhead time in seconds.</param>
        public void SetPlayhead(float time) => Playhead = Math.Clamp(time, 0f, Math.Max(Duration, FrameDuration));

        /// <summary>Snaps a time to the nearest whole frame.</summary>
        /// <param name="time">Time in seconds.</param>
        /// <returns>The nearest frame boundary.</returns>
        public float SnapToFrame(float time) => MathF.Round(time / FrameDuration) * FrameDuration;

        /// <summary>Snaps a time to the nearest whole frame, clamped to the sequence.</summary>
        /// <param name="time">Time in seconds.</param>
        public float SnapAndClamp(float time) => Math.Clamp(SnapToFrame(time), 0f, Math.Max(Duration, FrameDuration));

        /// <summary>Moves the playhead by whole frames.</summary>
        /// <param name="frames">Number of frames to advance; negative steps back.</param>
        public void StepFrames(int frames) =>
            SetPlayhead(SnapToFrame(Playhead) + (frames * FrameDuration));

        /// <summary>Clamps In, Out and the playhead into the current duration.</summary>
        public void Normalize()
        {
            FramesPerSecond = Math.Clamp(FramesPerSecond, 1f, 240f);
            Duration = Math.Max(FrameDuration, Duration);
            OutputWidth = Math.Max(16, OutputWidth);
            OutputHeight = Math.Max(16, OutputHeight);

            // Keep at least one frame between the in and out points. Clamping InPoint
            // all the way to Duration used to leave a zero-length range, which made the
            // playback clamp (InPoint + FrameDuration > Duration) throw on every frame.
            InPoint = Math.Clamp(InPoint, 0f, Math.Max(0f, Duration - FrameDuration));
            OutPoint = Math.Clamp(OutPoint, InPoint + FrameDuration, Duration);

            Playhead = Math.Clamp(Playhead, 0f, Duration);

            foreach (AnimationTrack track in Tracks)
            {
                if (track.ColorIndex < 0) track.ColorIndex = NextColorIndex();
                track.Normalize(this);
            }
        }

        /// <summary>Formats a time using the sequence's display mode.</summary>
        /// <param name="seconds">Time in seconds.</param>
        /// <returns>Formatted time text.</returns>
        public string FormatTime(float seconds) => FormatTime(seconds, TimeDisplay, FramesPerSecond);

        /// <summary>Formats a time in a given display mode.</summary>
        /// <param name="seconds">Time in seconds.</param>
        /// <param name="display">Display mode.</param>
        /// <param name="fps">Frame rate for frames and timecode.</param>
        /// <returns>Formatted time text.</returns>
        public static string FormatTime(float seconds, SequenceTimeDisplay display, float fps)
        {
            if (float.IsNaN(seconds) || float.IsInfinity(seconds)) seconds = 0f;
            fps = Math.Clamp(fps, 1f, 240f);

            switch (display)
            {
                case SequenceTimeDisplay.Frames:
                    return Math.Max(0, (int)MathF.Round(seconds * fps)).ToString();

                case SequenceTimeDisplay.Seconds:
                    return seconds.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + "s";

                default:
                    int totalFrames = Math.Max(0, (int)MathF.Round(seconds * fps));
                    int framesPerSecond = Math.Max(1, (int)MathF.Round(fps));
                    int frames = totalFrames % framesPerSecond;
                    int totalSeconds = totalFrames / framesPerSecond;
                    int secs = totalSeconds % 60;
                    int minutes = (totalSeconds / 60) % 60;
                    int hours = totalSeconds / 3600;
                    return $"{hours:00}:{minutes:00}:{secs:00}:{frames:00}";
            }
        }

        /// <summary>Creates a deep copy of the sequence.</summary>
        /// <returns>An independent sequence with the same content.</returns>
        public AnimationSequence Clone()
        {
            AnimationSequence clone = new();
            clone.CopyFrom(this, includeEditorState: true);
            return clone;
        }

        /// <summary>
        /// Copies another sequence's content into this instance. Used by undo so window
        /// references (and the selected track/clip) keep pointing at a live sequence.
        /// </summary>
        /// <param name="other">Sequence to copy from.</param>
        /// <param name="includeEditorState">Whether to copy the playhead as well.</param>
        public void CopyFrom(AnimationSequence other, bool includeEditorState = false)
        {
            ArgumentNullException.ThrowIfNull(other);
            Id = other.Id;
            Name = other.Name;
            WorldRelativePath = other.WorldRelativePath;
            FramesPerSecond = other.FramesPerSecond;
            Duration = other.Duration;
            InPoint = other.InPoint;
            OutPoint = other.OutPoint;
            Loop = other.Loop;
            TimeDisplay = other.TimeDisplay;
            OutputWidth = other.OutputWidth;
            OutputHeight = other.OutputHeight;
            if (includeEditorState) Playhead = other.Playhead;

            Tracks.Clear();
            foreach (AnimationTrack track in other.Tracks)
                Tracks.Add(track.Clone());

            Markers.Clear();
            foreach (AnimationMarker marker in other.Markers)
                Markers.Add(marker.Clone());
        }
    }

    /// <summary>
    /// One layer of the timeline. Today every track is an animation track bound to a single
    /// entity and holding clips; later track kinds (video, audio, activation) slot in here.
    /// </summary>
    public sealed class AnimationTrack
    {
        /// <summary>Stable identifier used by selection and persistence.</summary>
        public string Id { get; set; } = Guid.CreateVersion7().ToString();

        /// <summary>Name shown in the track header.</summary>
        public string Name { get; set; } = "Track";

        /// <summary>What kind of content the track holds.</summary>
        public AnimationTrackKind Kind { get; set; } = AnimationTrackKind.Animation;

        /// <summary>Whether the track is muted; muted tracks neither apply nor draw clips.</summary>
        public bool Muted { get; set; }

        /// <summary>Whether the track is locked against edits.</summary>
        public bool Locked { get; set; }

        /// <summary>Entity this track animates, or null when unbound.</summary>
        public uint? BoundEntityId { get; set; }

        /// <summary>Cached entity name so the header survives a world that is not loaded yet.</summary>
        public string? BoundEntityName { get; set; }

        /// <summary>Palette slot used for the header stripe and clip tint.</summary>
        public int ColorIndex { get; set; } = -1;

        /// <summary>Clips on this track. They may not overlap; editing operations enforce it.</summary>
        public List<AnimationClip> Clips { get; set; } = [];

        /// <summary>End of the last clip on this track.</summary>
        [JsonIgnore]
        public float ContentEnd
        {
            get
            {
                float end = 0f;
                foreach (AnimationClip clip in Clips) end = Math.Max(end, clip.End);
                return end;
            }
        }

        /// <summary>True when at least one clip carries authored keys.</summary>
        [JsonIgnore]
        public bool HasContent => Clips.Any(clip => clip.Properties.Count > 0);

        /// <summary>Returns the clip covering a sequence time, or null.</summary>
        /// <param name="time">Sequence time in seconds.</param>
        public AnimationClip? ClipAtTime(float time)
        {
            foreach (AnimationClip clip in Clips)
                if (time >= clip.Start && time < clip.End) return clip;
            return null;
        }

        /// <summary>Returns the first clip whose range intersects a range.</summary>
        /// <param name="start">Range start in seconds.</param>
        /// <param name="end">Range end in seconds.</param>
        /// <param name="except">Clip to ignore, usually the one being moved.</param>
        public AnimationClip? ClipOverlapping(float start, float end, AnimationClip? except = null)
        {
            foreach (AnimationClip clip in Clips)
            {
                if (ReferenceEquals(clip, except)) continue;
                if (clip.Start < end - 1e-4f && clip.End > start + 1e-4f) return clip;
            }
            return null;
        }

        /// <summary>Adds a clip at a start time and returns it.</summary>
        /// <param name="start">Start time in seconds.</param>
        /// <param name="length">Clip length in seconds.</param>
        /// <param name="name">Optional clip name.</param>
        public AnimationClip AddClip(float start, float length, string? name = null)
        {
            AnimationClip clip = new()
            {
                Start = Math.Max(0f, start),
                Length = Math.Max(1f / 60f, length),
                Name = string.IsNullOrWhiteSpace(name) ? $"Clip {Clips.Count + 1}" : name!,
            };
            Clips.Add(clip);
            SortClips();
            return clip;
        }

        /// <summary>Removes a clip from the track.</summary>
        /// <param name="clip">Clip to remove.</param>
        public bool RemoveClip(AnimationClip clip)
        {
            bool removed = Clips.Remove(clip);
            if (removed) SortClips();
            return removed;
        }

        /// <summary>Sorts clips by start time.</summary>
        public void SortClips() => Clips.Sort((left, right) => left.Start.CompareTo(right.Start));

        /// <summary>Clamps clips into the sequence duration and drops degenerate clips.</summary>
        /// <param name="sequence">Sequence the track belongs to.</param>
        public void Normalize(AnimationSequence sequence)
        {
            float minLength = sequence.FrameDuration;
            for (int i = Clips.Count - 1; i >= 0; i--)
            {
                AnimationClip clip = Clips[i];
                if (clip.Length < minLength) clip.Length = minLength;
                if (clip.Start < 0f) clip.Start = 0f;
                clip.InPoint = Math.Max(0f, clip.InPoint);
                if (float.IsNaN(clip.Start) || float.IsNaN(clip.Length)) Clips.RemoveAt(i);
            }
            SortClips();
        }

        /// <summary>Creates a deep copy of the track.</summary>
        public AnimationTrack Clone()
        {
            AnimationTrack clone = new();
            clone.CopyFrom(this);
            return clone;
        }

        /// <summary>Copies another track's content into this instance.</summary>
        /// <param name="other">Track to copy from.</param>
        public void CopyFrom(AnimationTrack other)
        {
            Id = other.Id;
            Name = other.Name;
            Kind = other.Kind;
            Muted = other.Muted;
            Locked = other.Locked;
            BoundEntityId = other.BoundEntityId;
            BoundEntityName = other.BoundEntityName;
            ColorIndex = other.ColorIndex;
            Clips.Clear();
            foreach (AnimationClip clip in other.Clips) Clips.Add(clip.Clone());
        }
    }

    /// <summary>
    /// A window into authored animation content: a start and length on the sequence, plus an
    /// in-point that trims into the clip's local content. Keys are stored in clip-local time,
    /// so moving a clip on the timeline never moves its keys.
    /// </summary>
    public sealed class AnimationClip
    {
        /// <summary>Stable identifier used by selection and persistence.</summary>
        public string Id { get; set; } = Guid.CreateVersion7().ToString();

        /// <summary>Name drawn on the clip strip.</summary>
        public string Name { get; set; } = "Clip";

        /// <summary>Sequence time where the clip starts, in seconds.</summary>
        public float Start { get; set; }

        /// <summary>Length of the clip on the sequence, in seconds.</summary>
        public float Length { get; set; } = 1f;

        /// <summary>
        /// Trim offset into the clip's local content, in seconds. Left-trimming a clip raises
        /// this so the keys stay where the artist placed them on the timeline.
        /// </summary>
        public float InPoint { get; set; }

        /// <summary>Sequence time where the clip ends, in seconds.</summary>
        [JsonIgnore]
        public float End => Start + Length;

        /// <summary>Content time covered by the clip window: <see cref="InPoint"/> through this.</summary>
        [JsonIgnore]
        public float ContentEnd => InPoint + Length;

        /// <summary>Animated properties in this clip.</summary>
        public List<AnimationProperty> Properties { get; set; } = [];

        /// <summary>Finds a property by component type and field name.</summary>
        /// <param name="componentType">Full component type name.</param>
        /// <param name="fieldName">Component field name.</param>
        public AnimationProperty? FindProperty(string componentType, string fieldName) =>
            Properties.FirstOrDefault(property =>
                string.Equals(property.ComponentType, componentType, StringComparison.Ordinal) &&
                string.Equals(property.FieldName, fieldName, StringComparison.Ordinal));

        /// <summary>Removes a property and its keys.</summary>
        /// <param name="property">Property to remove.</param>
        public bool RemoveProperty(AnimationProperty property) => Properties.Remove(property);

        /// <summary>Removes every property belonging to a component type.</summary>
        /// <param name="componentType">Full component type name.</param>
        public int RemovePropertiesForComponent(string componentType) =>
            Properties.RemoveAll(property =>
                string.Equals(property.ComponentType, componentType, StringComparison.Ordinal));

        /// <summary>True when any channel of any property owns keys.</summary>
        [JsonIgnore]
        public bool HasKeys => Properties.Any(property => property.Channels.Any(channel => channel.Curve.Length > 0));

        /// <summary>
        /// Every sequence time on which this clip has at least one key. Used to draw key
        /// markers on the clip strip and to snap playhead movement.
        /// </summary>
        /// <returns>Distinct, sorted sequence times.</returns>
        public IReadOnlyList<float> KeyTimes()
        {
            SortedSet<float> times = [];
            foreach (AnimationProperty property in Properties)
                foreach (AnimationChannel channel in property.Channels)
                    for (int i = 0; i < channel.Curve.Length; i++)
                    {
                        float local = channel.Curve[i].time;
                        if (local < InPoint - 1e-4f || local > ContentEnd + 1e-4f) continue;
                        times.Add(Start + (local - InPoint));
                    }
            return [.. times];
        }

        /// <summary>Converts a sequence time into this clip's local content time.</summary>
        /// <param name="sequenceTime">Sequence time in seconds.</param>
        /// <returns>The matching local time, clamped into the clip window.</returns>
        public float ToLocalTime(float sequenceTime) =>
            Math.Clamp(sequenceTime - Start + InPoint, InPoint, ContentEnd);

        /// <summary>Converts a local content time into a sequence time.</summary>
        /// <param name="localTime">Local time in seconds.</param>
        public float ToSequenceTime(float localTime) => Start + (localTime - InPoint);

        /// <summary>Clamps the clip window to the sequence duration, keeping it positive.</summary>
        /// <param name="sequence">Sequence the clip belongs to.</param>
        public void Normalize(AnimationSequence sequence)
        {
            Length = Math.Max(sequence.FrameDuration, Length);
            Start = Math.Clamp(Start, 0f, Math.Max(0f, sequence.Duration - sequence.FrameDuration));
            InPoint = Math.Max(0f, InPoint);
        }

        /// <summary>Creates a deep copy of the clip.</summary>
        public AnimationClip Clone()
        {
            AnimationClip clone = new();
            clone.CopyFrom(this);
            return clone;
        }

        /// <summary>Copies another clip's content into this instance.</summary>
        /// <param name="other">Clip to copy from.</param>
        public void CopyFrom(AnimationClip other)
        {
            Id = other.Id;
            Name = other.Name;
            Start = other.Start;
            Length = other.Length;
            InPoint = other.InPoint;
            Properties.Clear();
            foreach (AnimationProperty property in other.Properties)
                Properties.Add(property.Clone());
        }

        /// <summary>Removes channels that own no keys.</summary>
        public void PruneEmptyChannels()
        {
            foreach (AnimationProperty property in Properties)
                property.Channels.RemoveAll(channel => channel.Curve.Length == 0);
            Properties.RemoveAll(property => property.Channels.Count == 0);
        }
    }

    /// <summary>
    /// One animated component field inside a clip: what to write and in what shape, plus the
    /// per-component channels that carry the keys.
    /// </summary>
    public sealed class AnimationProperty
    {
        /// <summary>Full type name of the component that owns the field.</summary>
        public string ComponentType { get; set; } = string.Empty;

        /// <summary>Name of the component field.</summary>
        public string FieldName { get; set; } = string.Empty;

        /// <summary>Shape of the field, which decides how many channels it owns.</summary>
        public AnimationValueKind Kind { get; set; }

        /// <summary>Label drawing on the dope sheet row, e.g. "Position".</summary>
        public string DisplayName { get; set; } = string.Empty;

        /// <summary>Full enum type name for <see cref="AnimationValueKind.Enum"/> properties.</summary>
        public string? EnumTypeName { get; set; }

        /// <summary>True when Euler rotation channels are stored in degrees.</summary>
        public bool Degrees { get; set; } = true;

        /// <summary>True when a colour property animates its alpha channel too.</summary>
        public bool ShowAlpha { get; set; } = true;

        /// <summary>Channels in axis order (X/Y/Z/W or R/G/B/A).</summary>
        public List<AnimationChannel> Channels { get; set; } = [];

        /// <summary>Finds a channel by component index.</summary>
        /// <param name="index">Channel component index.</param>
        public AnimationChannel? FindChannel(int index) =>
            Channels.FirstOrDefault(channel => channel.Index == index);

        /// <summary>True when any channel owns keys.</summary>
        [JsonIgnore]
        public bool HasKeys => Channels.Any(channel => channel.Curve.Length > 0);

        /// <summary>Creates a deep copy of the property and all channels.</summary>
        public AnimationProperty Clone()
        {
            AnimationProperty clone = new();
            clone.CopyFrom(this);
            return clone;
        }

        /// <summary>Copies another property's content into this instance.</summary>
        /// <param name="other">Property to copy from.</param>
        public void CopyFrom(AnimationProperty other)
        {
            ComponentType = other.ComponentType;
            FieldName = other.FieldName;
            Kind = other.Kind;
            DisplayName = other.DisplayName;
            EnumTypeName = other.EnumTypeName;
            Degrees = other.Degrees;
            ShowAlpha = other.ShowAlpha;
            Channels.Clear();
            foreach (AnimationChannel channel in other.Channels)
                Channels.Add(channel.Clone());
        }
    }

    /// <summary>
    /// One scalar animation channel: a curve plus the component index it drives.
    /// </summary>
    public sealed class AnimationChannel
    {
        /// <summary>Component index inside the field: 0-3 (X/Y/Z/W or RGBA).</summary>
        public int Index { get; set; }

        /// <summary>Short axis label, e.g. "X".</summary>
        public string Name { get; set; } = "X";

        /// <summary>Full label drawn in the dope sheet, e.g. "Position X".</summary>
        public string DisplayName { get; set; } = string.Empty;

        /// <summary>Whether the channel contributes to the applied value.</summary>
        public bool Enabled { get; set; } = true;

        /// <summary>Keys for this channel, in clip-local time.</summary>
        public MathUtilities.Curve Curve { get; set; } = new();

        /// <summary>Creates a deep copy of the channel.</summary>
        public AnimationChannel Clone() => new()
        {
            Index = Index,
            Name = Name,
            DisplayName = DisplayName,
            Enabled = Enabled,
            Curve = Curve.Clone(),
        };
    }

    /// <summary>
    /// A named ruler marker. The model persists markers so a later editing pass can show
    /// them; the first animation window pass does not expose their UI yet.
    /// </summary>
    public sealed class AnimationMarker
    {
        /// <summary>Marker name.</summary>
        public string Name { get; set; } = "Marker";

        /// <summary>Sequence time in seconds.</summary>
        public float Time { get; set; }

        /// <summary>Optional display colour as a hex string.</summary>
        public string? Color { get; set; }

        /// <summary>Creates a deep copy of the marker.</summary>
        public AnimationMarker Clone() => new()
        {
            Name = Name,
            Time = Time,
            Color = Color,
        };
    }
}
