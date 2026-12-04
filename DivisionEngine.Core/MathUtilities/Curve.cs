//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using System.Globalization;
using System.Text;

namespace DivisionEngine.MathUtilities
{
    /// <summary>
    /// Determines how a <see cref="Curve"/> behaves outside of its keyed time range.
    /// </summary>
    public enum CurveWrapMode
    {
        /// <summary>Evaluates once and holds the closest endpoint after the range.</summary>
        Once = 0,

        /// <summary>Repeats the curve after the range.</summary>
        Loop = 1,

        /// <summary>Repeats the curve in reverse every other pass.</summary>
        PingPong = 2,

        /// <summary>Uses the engine default (clamped) behavior.</summary>
        Default = 3,

        /// <summary>Holds the closest endpoint value outside of the range.</summary>
        Clamp = 4,

        /// <summary>Playback clamps forever at the last value.</summary>
        ClampForever = 5,
    }

    /// <summary>
    /// Selects which of a <see cref="CurveKey"/>'s tangent weights are active.
    /// </summary>
    [Flags]
    public enum CurveWeightedMode
    {
        /// <summary>Both tangents use the standard one-third weight.</summary>
        None = 0,

        /// <summary>The incoming tangent uses <see cref="CurveKey.inWeight"/>.</summary>
        In = 1,

        /// <summary>The outgoing tangent uses <see cref="CurveKey.outWeight"/>.</summary>
        Out = 2,

        /// <summary>Both tangents use their explicit weights.</summary>
        Both = In | Out,
    }

    /// <summary>
    /// A single key on a <see cref="Curve"/>: a time/value pair plus the tangents and
    /// weights that shape the segments on either side of it.
    /// </summary>
    /// <remarks>
    /// The tangent weights work the same way as Unity's <c>Keyframe</c> weights. The
    /// default weight is one third, which places the cubic Bezier control point a third
    /// of the way along the segment and reproduces a standard cubic Hermite curve.
    /// </remarks>
    public struct CurveKey : IEquatable<CurveKey>
    {
        /// <summary>
        /// Weight used when a tangent is not explicitly weighted.
        /// </summary>
        public const float DefaultWeight = 1f / 3f;

        /// <summary>Position of the key on the horizontal axis.</summary>
        public float time;

        /// <summary>Value of the curve at <see cref="time"/>.</summary>
        public float value;

        /// <summary>Slope entering this key from the previous key.</summary>
        public float inTangent;

        /// <summary>Slope leaving this key toward the next key.</summary>
        public float outTangent;

        /// <summary>Weight of the incoming tangent when <see cref="weightedMode"/> allows it.</summary>
        public float inWeight;

        /// <summary>Weight of the outgoing tangent when <see cref="weightedMode"/> allows it.</summary>
        public float outWeight;

        /// <summary>Which tangent weights are active for this key.</summary>
        public CurveWeightedMode weightedMode;

        /// <summary>
        /// Creates a key with zero tangents and the standard one-third weights.
        /// </summary>
        /// <param name="time">Position of the key on the horizontal axis.</param>
        /// <param name="value">Value of the curve at <paramref name="time"/>.</param>
        public CurveKey(float time, float value)
            : this(time, value, 0f, 0f)
        {
        }

        /// <summary>
        /// Creates a key with explicit tangents and the standard one-third weights.
        /// </summary>
        /// <param name="time">Position of the key on the horizontal axis.</param>
        /// <param name="value">Value of the curve at <paramref name="time"/>.</param>
        /// <param name="inTangent">Slope entering the key.</param>
        /// <param name="outTangent">Slope leaving the key.</param>
        public CurveKey(float time, float value, float inTangent, float outTangent)
            : this(time, value, inTangent, outTangent, DefaultWeight, DefaultWeight, CurveWeightedMode.None)
        {
        }

        /// <summary>
        /// Creates a fully specified key.
        /// </summary>
        /// <param name="time">Position of the key on the horizontal axis.</param>
        /// <param name="value">Value of the curve at <paramref name="time"/>.</param>
        /// <param name="inTangent">Slope entering the key.</param>
        /// <param name="outTangent">Slope leaving the key.</param>
        /// <param name="inWeight">Weight of the incoming tangent.</param>
        /// <param name="outWeight">Weight of the outgoing tangent.</param>
        /// <param name="weightedMode">Which tangent weights are active.</param>
        public CurveKey(float time, float value, float inTangent, float outTangent,
            float inWeight, float outWeight, CurveWeightedMode weightedMode = CurveWeightedMode.None)
        {
            this.time = time;
            this.value = value;
            this.inTangent = inTangent;
            this.outTangent = outTangent;
            this.inWeight = inWeight;
            this.outWeight = outWeight;
            this.weightedMode = weightedMode;
        }

        /// <inheritdoc />
        public readonly bool Equals(CurveKey other) =>
            time.Equals(other.time) &&
            value.Equals(other.value) &&
            inTangent.Equals(other.inTangent) &&
            outTangent.Equals(other.outTangent) &&
            inWeight.Equals(other.inWeight) &&
            outWeight.Equals(other.outWeight) &&
            weightedMode == other.weightedMode;

        /// <inheritdoc />
        public readonly override bool Equals(object? obj) => obj is CurveKey other && Equals(other);

        /// <inheritdoc />
        public readonly override int GetHashCode() =>
            HashCode.Combine(time, value, inTangent, outTangent, inWeight, outWeight, weightedMode);

        /// <summary>
        /// Compares two keys by value.
        /// </summary>
        public static bool operator ==(CurveKey left, CurveKey right) => left.Equals(right);

        /// <summary>
        /// Compares two keys by value.
        /// </summary>
        public static bool operator !=(CurveKey left, CurveKey right) => !left.Equals(right);

        /// <inheritdoc />
        public readonly override string ToString() =>
            FormattableString.Invariant($"({time:0.###}, {value:0.###})");
    }

    /// <summary>
    /// A keyed animation curve with cubic interpolation, matching the behavior of Unity's
    /// <c>AnimationCurve</c>. It stores an ordered list of <see cref="CurveKey"/> values and
    /// evaluates a value for any time, extrapolating with the configured wrap modes.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Between two keys the curve is a cubic Hermite spline. Keys with an explicit
    /// <see cref="CurveWeightedMode"/> use weighted Bezier tangents instead, which is what
    /// Unity does for keys whose weights have been edited.
    /// </para>
    /// <para>
    /// A newly constructed curve is empty. Use <see cref="Linear"/>,
    /// <see cref="EaseInOut"/> or <see cref="Constant"/> for the conventional two-key
    /// starting shapes.
    /// </para>
    /// <para>
    /// Curves are mutable reference types. A component that exposes one should call
    /// <see cref="Clone"/> in its own <c>Clone</c> method so duplicated entities do not
    /// share the same curve instance.
    /// </para>
    /// </remarks>
    public sealed class Curve : IEquatable<Curve>
    {
        private readonly List<CurveKey> keyList = [];

        /// <summary>
        /// How the curve behaves before its first key.
        /// </summary>
        public CurveWrapMode PreWrapMode { get; set; } = CurveWrapMode.Clamp;

        /// <summary>
        /// How the curve behaves after its last key.
        /// </summary>
        public CurveWrapMode PostWrapMode { get; set; } = CurveWrapMode.Clamp;

        /// <summary>
        /// Number of keys on the curve.
        /// </summary>
        public int Length => keyList.Count;

        /// <summary>
        /// Gets a copy of every key, ordered by time.
        /// </summary>
        public CurveKey[] Keys => [.. keyList];

        /// <summary>
        /// Gets or sets the key at <paramref name="index"/>.
        /// </summary>
        /// <remarks>Assigning a key re-sorts the list so keys always stay ordered by time.</remarks>
        public CurveKey this[int index]
        {
            get => keyList[index];
            set
            {
                keyList[index] = value;
                SortKeys();
            }
        }

        /// <summary>
        /// Creates an empty curve with clamped wrap modes.
        /// </summary>
        public Curve()
        {
        }

        /// <summary>
        /// Creates a curve from a set of keys.
        /// </summary>
        /// <param name="keys">Keys to copy onto the curve.</param>
        public Curve(IEnumerable<CurveKey> keys) => SetKeys(keys);

        /// <summary>
        /// Creates a deep copy of another curve.
        /// </summary>
        /// <param name="other">Curve to copy.</param>
        public Curve(Curve other)
        {
            ArgumentNullException.ThrowIfNull(other);
            PreWrapMode = other.PreWrapMode;
            PostWrapMode = other.PostWrapMode;
            keyList.AddRange(other.keyList);
        }

        /// <summary>
        /// Evaluates the curve at a time. Times outside of the keyed range are wrapped or
        /// clamped according to <see cref="PreWrapMode"/> and <see cref="PostWrapMode"/>.
        /// </summary>
        /// <param name="time">Time to sample.</param>
        /// <returns>The value of the curve at <paramref name="time"/>.</returns>
        public float Evaluate(float time)
        {
            if (float.IsNaN(time)) return 0f;

            int count = keyList.Count;
            if (count == 0) return 0f;
            if (count == 1) return keyList[0].value;
            if (float.IsPositiveInfinity(time)) return keyList[^1].value;
            if (float.IsNegativeInfinity(time)) return keyList[0].value;

            CurveKey first = keyList[0];
            CurveKey last = keyList[^1];
            if (last.time <= first.time) return last.value;

            if (time < first.time) time = WrapTime(time, first.time, last.time, PreWrapMode);
            else if (time > last.time) time = WrapTime(time, first.time, last.time, PostWrapMode);

            if (time <= first.time) return first.value;
            if (time >= last.time) return last.value;

            // Keys are sorted, so find the segment containing the sample with a binary
            // search. The two keys around the sample are then interpolated directly.
            int low = 0;
            int high = count - 1;
            while (high - low > 1)
            {
                int middle = (low + high) / 2;
                if (keyList[middle].time <= time) low = middle;
                else high = middle;
            }
            return EvaluateSegment(keyList[low], keyList[high], time);
        }

        /// <summary>
        /// Adds a key, replacing any existing key at the same time.
        /// </summary>
        /// <param name="time">Position of the key on the horizontal axis.</param>
        /// <param name="value">Value of the curve at <paramref name="time"/>.</param>
        /// <returns>Index of the key in the ordered key list.</returns>
        public int AddKey(float time, float value) => AddKey(new CurveKey(time, value));

        /// <summary>
        /// Adds a key, replacing any existing key at the same time.
        /// </summary>
        /// <param name="key">Key to add.</param>
        /// <returns>Index of the key in the ordered key list.</returns>
        public int AddKey(CurveKey key)
        {
            int existing = IndexOfTime(key.time);
            if (existing >= 0)
            {
                keyList[existing] = key;
                return existing;
            }

            int index = keyList.FindIndex(other => other.time > key.time);
            if (index < 0) index = keyList.Count;
            keyList.Insert(index, key);
            return index;
        }

        /// <summary>
        /// Moves a key to a new time/value. The key keeps its tangents and weights.
        /// </summary>
        /// <param name="index">Index of the key to move.</param>
        /// <param name="key">New key value.</param>
        /// <returns>The key's index after the list is re-sorted.</returns>
        public int MoveKey(int index, CurveKey key)
        {
            if (index < 0 || index >= keyList.Count)
                throw new ArgumentOutOfRangeException(nameof(index));

            keyList.RemoveAt(index);
            return AddKey(key);
        }

        /// <summary>
        /// Removes the key at an index.
        /// </summary>
        /// <param name="index">Index of the key to remove.</param>
        public void RemoveKey(int index)
        {
            if (index < 0 || index >= keyList.Count)
                throw new ArgumentOutOfRangeException(nameof(index));
            keyList.RemoveAt(index);
        }

        /// <summary>
        /// Removes every key from the curve.
        /// </summary>
        public void ClearKeys() => keyList.Clear();

        /// <summary>
        /// Replaces every key on the curve.
        /// </summary>
        /// <param name="newKeys">Keys to copy onto the curve.</param>
        public void SetKeys(IEnumerable<CurveKey> newKeys)
        {
            ArgumentNullException.ThrowIfNull(newKeys);
            keyList.Clear();
            keyList.AddRange(newKeys);
            SortKeys();
        }

        /// <summary>
        /// Smooths the incoming and outgoing tangents of a key.
        /// </summary>
        /// <param name="index">Index of the key to smooth.</param>
        /// <param name="weight">
        /// Strength of the smoothing. Zero makes the key's tangents flat; one uses the
        /// full slope shared by its neighbouring segments.
        /// </param>
        public void SmoothTangents(int index, float weight)
        {
            if (index < 0 || index >= keyList.Count)
                throw new ArgumentOutOfRangeException(nameof(index));

            CurveKey key = keyList[index];
            float slope = 0f;
            int count = keyList.Count;

            if (count > 1)
            {
                if (index == 0)
                {
                    CurveKey next = keyList[1];
                    slope = Slope(key, next);
                }
                else if (index == count - 1)
                {
                    CurveKey previous = keyList[index - 1];
                    slope = Slope(previous, key);
                }
                else
                {
                    CurveKey previous = keyList[index - 1];
                    CurveKey next = keyList[index + 1];
                    float leftSlope = Slope(previous, key);
                    float rightSlope = Slope(key, next);

                    // A local minimum or maximum must not carry a slope through the key,
                    // otherwise the cubic overshoots the value the artist placed.
                    slope = leftSlope * rightSlope <= 0f ? 0f : (leftSlope + rightSlope) * 0.5f;
                }
            }

            float tangent = slope * Math.Clamp(weight, 0f, 1f);
            key.inTangent = tangent;
            key.outTangent = tangent;
            keyList[index] = key;
        }

        /// <summary>
        /// Creates a deep copy of this curve.
        /// </summary>
        /// <returns>A new curve with the same keys and wrap modes.</returns>
        public Curve Clone() => new(this);

        /// <summary>
        /// Creates a curve from a linear ramp between two points.
        /// </summary>
        /// <param name="timeStart">Time of the first key.</param>
        /// <param name="valueStart">Value of the first key.</param>
        /// <param name="timeEnd">Time of the last key.</param>
        /// <param name="valueEnd">Value of the last key.</param>
        /// <returns>A two-key linear curve.</returns>
        public static Curve Linear(float timeStart, float valueStart, float timeEnd, float valueEnd)
        {
            float slope = timeEnd != timeStart ? (valueEnd - valueStart) / (timeEnd - timeStart) : 0f;
            return new Curve
            {
                PreWrapMode = CurveWrapMode.Clamp,
                PostWrapMode = CurveWrapMode.Clamp,
            }.AddKeys(
                new CurveKey(timeStart, valueStart, slope, slope),
                new CurveKey(timeEnd, valueEnd, slope, slope));
        }

        /// <summary>
        /// Creates an ease-in-out curve between two points: the keys at each end have flat
        /// tangents, so the curve starts and ends gently.
        /// </summary>
        /// <param name="timeStart">Time of the first key.</param>
        /// <param name="valueStart">Value of the first key.</param>
        /// <param name="timeEnd">Time of the last key.</param>
        /// <param name="valueEnd">Value of the last key.</param>
        /// <returns>A two-key flat-tangent curve.</returns>
        public static Curve EaseInOut(float timeStart, float valueStart, float timeEnd, float valueEnd) =>
            new Curve().AddKeys(
                new CurveKey(timeStart, valueStart),
                new CurveKey(timeEnd, valueEnd));

        /// <summary>
        /// Creates a curve that holds one value across a time range.
        /// </summary>
        /// <param name="timeStart">Time of the first key.</param>
        /// <param name="timeEnd">Time of the last key.</param>
        /// <param name="value">Value held across the range.</param>
        /// <returns>A two-key constant curve.</returns>
        public static Curve Constant(float timeStart, float timeEnd, float value) =>
            new Curve().AddKeys(
                new CurveKey(timeStart, value),
                new CurveKey(timeEnd, value));

        /// <summary>
        /// Parses the text produced by <see cref="ToString"/>.
        /// </summary>
        /// <param name="text">Serialized curve text.</param>
        /// <returns>A new curve, or an empty curve when the text cannot be parsed.</returns>
        public static Curve Parse(string? text) => TryParse(text, out Curve? curve) ? curve! : new Curve();

        /// <summary>
        /// Attempts to parse the text produced by <see cref="ToString"/>.
        /// </summary>
        /// <param name="text">Serialized curve text.</param>
        /// <param name="curve">Parsed curve on success.</param>
        /// <returns>True when <paramref name="text"/> was a valid serialized curve.</returns>
        public static bool TryParse(string? text, out Curve? curve)
        {
            curve = null;
            if (string.IsNullOrWhiteSpace(text)) return false;

            string trimmed = text.Trim();
            if (!trimmed.StartsWith("(Curve:", StringComparison.Ordinal) ||
                !trimmed.EndsWith(')')) return false;

            string body = trimmed[7..^1];
            string[] sections = body.Split(':');
            if (sections.Length != 3) return false;

            Curve parsed = new();
            if (Enum.TryParse(sections[0], true, out CurveWrapMode preWrap))
                parsed.PreWrapMode = preWrap;
            if (Enum.TryParse(sections[1], true, out CurveWrapMode postWrap))
                parsed.PostWrapMode = postWrap;

            string keysText = sections[2];
            if (!string.IsNullOrWhiteSpace(keysText))
            {
                foreach (string keyText in keysText.Split(';'))
                {
                    string[] parts = keyText.Split(',');
                    if (parts.Length != 7) return false;

                    if (!TryParseFloat(parts[0], out float time) ||
                        !TryParseFloat(parts[1], out float value) ||
                        !TryParseFloat(parts[2], out float inTangent) ||
                        !TryParseFloat(parts[3], out float outTangent) ||
                        !TryParseFloat(parts[4], out float inWeight) ||
                        !TryParseFloat(parts[5], out float outWeight))
                    {
                        return false;
                    }

                    if (!Enum.TryParse(parts[6], true, out CurveWeightedMode weightedMode))
                        weightedMode = CurveWeightedMode.None;

                    parsed.AddKey(new CurveKey(time, value, inTangent, outTangent,
                        inWeight, outWeight, weightedMode));
                }
            }

            curve = parsed;
            return true;
        }

        /// <inheritdoc />
        public bool Equals(Curve? other)
        {
            if (other is null) return false;
            if (ReferenceEquals(this, other)) return true;
            if (PreWrapMode != other.PreWrapMode ||
                PostWrapMode != other.PostWrapMode ||
                keyList.Count != other.keyList.Count)
            {
                return false;
            }

            for (int i = 0; i < keyList.Count; i++)
                if (!keyList[i].Equals(other.keyList[i])) return false;
            return true;
        }

        /// <inheritdoc />
        public override bool Equals(object? obj) => obj is Curve other && Equals(other);

        /// <inheritdoc />
        public override int GetHashCode()
        {
            HashCode hash = new();
            hash.Add(PreWrapMode);
            hash.Add(PostWrapMode);
            foreach (CurveKey key in keyList) hash.Add(key);
            return hash.ToHashCode();
        }

        /// <summary>
        /// Serializes the curve into the compact text format consumed by <see cref="TryParse"/>.
        /// </summary>
        /// <returns>Serialized curve text.</returns>
        public override string ToString()
        {
            StringBuilder text = new("(Curve:");
            text.Append(PreWrapMode.ToString());
            text.Append(':');
            text.Append(PostWrapMode.ToString());
            text.Append(':');

            for (int i = 0; i < keyList.Count; i++)
            {
                if (i > 0) text.Append(';');
                CurveKey key = keyList[i];
                text.Append(FormatFloat(key.time)).Append(',');
                text.Append(FormatFloat(key.value)).Append(',');
                text.Append(FormatFloat(key.inTangent)).Append(',');
                text.Append(FormatFloat(key.outTangent)).Append(',');
                text.Append(FormatFloat(key.inWeight)).Append(',');
                text.Append(FormatFloat(key.outWeight)).Append(',');
                text.Append(key.weightedMode.ToString());
            }

            text.Append(')');
            return text.ToString();
        }

        private Curve AddKeys(params CurveKey[] newKeys)
        {
            foreach (CurveKey key in newKeys) AddKey(key);
            return this;
        }

        private int IndexOfTime(float time)
        {
            // Keys can be loaded from files that were written by another runtime, so
            // compare times with a small tolerance instead of requiring bit equality.
            for (int i = 0; i < keyList.Count; i++)
                if (Math.Abs(keyList[i].time - time) <= 1e-6f) return i;
            return -1;
        }

        private void SortKeys() => keyList.Sort((left, right) => left.time.CompareTo(right.time));

        private static float Slope(CurveKey from, CurveKey to)
        {
            float delta = to.time - from.time;
            return delta > 0f ? (to.value - from.value) / delta : 0f;
        }

        private static float WrapTime(float time, float start, float end, CurveWrapMode mode)
        {
            float range = end - start;
            if (range <= 0f) return start;

            switch (mode)
            {
                case CurveWrapMode.Loop:
                    return start + PositiveModulo(time - start, range);

                case CurveWrapMode.PingPong:
                    float period = range * 2f;
                    float phase = PositiveModulo(time - start, period);
                    if (phase > range) phase = period - phase;
                    return start + phase;

                default:
                    // Once, Default, Clamp and ClampForever all hold the nearest endpoint
                    // for a standalone curve; the distinction matters to clip playback,
                    // not to sampling a single curve.
                    return Math.Clamp(time, start, end);
            }
        }

        private static float PositiveModulo(float value, float modulus)
        {
            float result = value % modulus;
            return result < 0f ? result + modulus : result;
        }

        private static float EvaluateSegment(CurveKey from, CurveKey to, float time)
        {
            float delta = to.time - from.time;
            if (delta <= 0f) return to.value;

            bool weightedOut = (from.weightedMode & CurveWeightedMode.Out) != 0;
            bool weightedIn = (to.weightedMode & CurveWeightedMode.In) != 0;

            if (!weightedOut && !weightedIn)
            {
                // Standard cubic Hermite basis.
                float t = (time - from.time) / delta;
                float t2 = t * t;
                float t3 = t2 * t;
                float h00 = (2f * t3) - (3f * t2) + 1f;
                float h10 = t3 - (2f * t2) + t;
                float h01 = (-2f * t3) + (3f * t2);
                float h11 = t3 - t2;
                return (h00 * from.value) + (h10 * delta * from.outTangent) +
                       (h01 * to.value) + (h11 * delta * to.inTangent);
            }

            // Weighted keys become a cubic Bezier. The default weight of one third puts
            // the control points exactly where an unweighted Hermite curve would have
            // them, so weighted and unweighted curves agree at the default settings.
            float fromWeight = weightedOut ? Math.Clamp(from.outWeight, 0f, 1f) : CurveKey.DefaultWeight;
            float toWeight = weightedIn ? Math.Clamp(to.inWeight, 0f, 1f) : CurveKey.DefaultWeight;

            float x1 = from.time + (delta * fromWeight);
            float y1 = from.value + (from.outTangent * delta * fromWeight);
            float x2 = to.time - (delta * toWeight);
            float y2 = to.value - (to.inTangent * delta * toWeight);
            float u = SolveBezierTime(from.time, x1, x2, to.time, time);
            return Bezier(from.value, y1, y2, to.value, u);
        }

        private static float SolveBezierTime(float x0, float x1, float x2, float x3, float time)
        {
            // Newton-Raphson first for speed, then bisection if the derivative is flat
            // (heavy weights can produce a stationary point in the middle of a segment).
            float u = Math.Clamp((time - x0) / (x3 - x0), 0f, 1f);
            for (int i = 0; i < 8; i++)
            {
                float error = Bezier(x0, x1, x2, x3, u) - time;
                if (Math.Abs(error) <= 1e-5f * Math.Max(1f, Math.Abs(time))) return u;

                float derivative = BezierDerivative(x0, x1, x2, x3, u);
                if (Math.Abs(derivative) < 1e-7f) break;

                float next = u - (error / derivative);
                if (next < 0f || next > 1f) break;
                u = next;
            }

            float low = 0f;
            float high = 1f;
            for (int i = 0; i < 32; i++)
            {
                float middle = (low + high) * 0.5f;
                if (Bezier(x0, x1, x2, x3, middle) < time) low = middle;
                else high = middle;
            }
            return (low + high) * 0.5f;
        }

        private static float Bezier(float p0, float p1, float p2, float p3, float u)
        {
            float v = 1f - u;
            return (v * v * v * p0) + (3f * v * v * u * p1) +
                   (3f * v * u * u * p2) + (u * u * u * p3);
        }

        private static float BezierDerivative(float p0, float p1, float p2, float p3, float u)
        {
            float v = 1f - u;
            return (3f * v * v * (p1 - p0)) + (6f * v * u * (p2 - p1)) +
                   (3f * u * u * (p3 - p2));
        }

        private static string FormatFloat(float value) =>
            value.ToString("G9", CultureInfo.InvariantCulture);

        private static bool TryParseFloat(string text, out float value) =>
            float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }
}
