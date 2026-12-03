//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using System.Diagnostics;

namespace DivisionEngine
{
    /// <summary>
    /// One of the callbacks a <see cref="SystemBase"/> can override.
    /// </summary>
    public enum SystemCallback
    {
        /// <summary>Called once when the application starts.</summary>
        AppStart = 0,
        /// <summary>Called once when a world starts.</summary>
        Awake = 1,
        /// <summary>Called once per frame while the world is running.</summary>
        Update = 2,
        /// <summary>Called once per editor frame, even when not running.</summary>
        EditorUpdate = 3,
        /// <summary>Called once per frame after <see cref="Update"/>.</summary>
        FixedUpdate = 4,
        /// <summary>Called when the world is stopped or replaced.</summary>
        Unload = 5,
        /// <summary>Called when the application exits.</summary>
        AppExit = 6,
        /// <summary>Called before every render thread step.</summary>
        Render = 7,
    }

    /// <summary>
    /// Runtime counters for one system instance: how often each callback ran, how long
    /// it took, and whether it threw. Written by <see cref="World"/> and read by the
    /// editor's Systems window.
    /// </summary>
    public sealed class SystemRuntimeStats
    {
        private const int CallbackCount = 8;
        private const long FailureLogInterval = 300;

        private readonly long[] callCounts = new long[CallbackCount];
        private readonly long[] lastElapsedTicks = new long[CallbackCount];
        private readonly long[] totalElapsedTicks = new long[CallbackCount];

        private readonly Lock errorLock = new();
        private long failureCount;
        private string? lastError;
        private string? lastErrorMessage;
        private SystemCallback? lastErrorCallback;
        private DateTime? lastErrorUtc;
        private long errorSequence;

        /// <summary>Number of times a callback threw.</summary>
        public long FailureCount => Interlocked.Read(ref failureCount);

        /// <summary>Full text of the most recent exception, or null.</summary>
        public string? LastError
        {
            get { lock (errorLock) return lastError; }
        }

        /// <summary>Callback that produced <see cref="LastError"/>, or null.</summary>
        public SystemCallback? LastErrorCallback
        {
            get { lock (errorLock) return lastErrorCallback; }
        }

        /// <summary>UTC time of the most recent failure, or null.</summary>
        public DateTime? LastErrorUtc
        {
            get { lock (errorLock) return lastErrorUtc; }
        }

        /// <summary>How many times <paramref name="callback"/> has been invoked.</summary>
        public long GetCallCount(SystemCallback callback) =>
            Interlocked.Read(ref callCounts[(int)callback]);

        /// <summary>Duration of the most recent invocation of <paramref name="callback"/>.</summary>
        public TimeSpan GetLastDuration(SystemCallback callback) =>
            TicksToTimeSpan(Interlocked.Read(ref lastElapsedTicks[(int)callback]));

        /// <summary>Sum of all recorded invocations of <paramref name="callback"/>.</summary>
        public TimeSpan GetTotalDuration(SystemCallback callback) =>
            TicksToTimeSpan(Interlocked.Read(ref totalElapsedTicks[(int)callback]));

        /// <summary>Total number of callback invocations across every lifecycle phase.</summary>
        public long GetTotalCallCount()
        {
            long total = 0;
            for (int i = 0; i < CallbackCount; i++) total += Interlocked.Read(ref callCounts[i]);
            return total;
        }

        internal void RecordSuccess(SystemCallback callback, long startTimestamp)
        {
            long elapsed = Stopwatch.GetTimestamp() - startTimestamp;
            if (elapsed < 0) elapsed = 0;

            int index = (int)callback;
            Interlocked.Increment(ref callCounts[index]);
            Interlocked.Exchange(ref lastElapsedTicks[index], elapsed);
            Interlocked.Add(ref totalElapsedTicks[index], elapsed);
        }

        /// <summary>
        /// Records a failure and returns true when the failure should be written to the
        /// log. The first failure and any change of message are always logged; repeated
        /// identical failures are throttled so one broken system cannot flood the console.
        /// </summary>
        internal bool RecordFailure(SystemCallback callback, long startTimestamp, Exception exception)
        {
            long elapsed = Stopwatch.GetTimestamp() - startTimestamp;
            if (elapsed < 0) elapsed = 0;

            int index = (int)callback;
            Interlocked.Increment(ref callCounts[index]);
            Interlocked.Exchange(ref lastElapsedTicks[index], elapsed);
            Interlocked.Add(ref totalElapsedTicks[index], elapsed);
            Interlocked.Increment(ref failureCount);

            lock (errorLock)
            {
                bool messageChanged = !string.Equals(lastErrorMessage, exception.Message, StringComparison.Ordinal);
                lastErrorMessage = exception.Message;
                lastError = exception.ToString();
                lastErrorCallback = callback;
                lastErrorUtc = DateTime.UtcNow;
                errorSequence++;

                bool shouldLog = messageChanged || errorSequence == 1 ||
                                 errorSequence % FailureLogInterval == 0;
                return shouldLog;
            }
        }

        private static TimeSpan TicksToTimeSpan(long ticks) =>
            TimeSpan.FromSeconds(ticks / (double)Stopwatch.Frequency);
    }
}
