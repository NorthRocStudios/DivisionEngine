//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Animations;
using DivisionEngine.Projects;
using System;
using System.Collections.Generic;
using System.Linq;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Owns the animation sequences the window edits: the project's saved list when a project
    /// is open, an in-memory list otherwise, plus the active sequence shared by the window,
    /// playback and recording.
    /// </summary>
    /// <remarks>
    /// Sequences are stored in <see cref="DivisionProject.Sequences"/> so they save and load
    /// with the project. This class exists instead of putting that logic in the window because
    /// the playback and recording services also need the active sequence, and a static owner
    /// keeps those references identical across window instances.
    /// </remarks>
    public static class AnimationWorkspace
    {
        private static readonly List<AnimationSequence> scratchSequences = [];
        private static AnimationSequence? activeSequence;
        private static AnimationSequence? boundServiceSequence;
        private static World? boundServiceWorld;
        private static bool initialized;

        /// <summary>Raised when sequences are added, removed or renamed.</summary>
        public static event Action? SequencesChanged;

        /// <summary>Raised when the active sequence changes.</summary>
        public static event Action<AnimationSequence?>? ActiveChanged;

        /// <summary>All sequences of the open project, or the in-memory list when none is open.</summary>
        public static IReadOnlyList<AnimationSequence> Sequences
        {
            get
            {
                EnsureInitialized();
                return ProjectManager.CurrentProjectData?.Sequences ?? scratchSequences;
            }
        }

        /// <summary>Sequence currently shown by the animation window.</summary>
        public static AnimationSequence? Active
        {
            get
            {
                EnsureInitialized();
                return activeSequence;
            }
        }

        /// <summary>Picks or creates the sequence the animation window should open with.</summary>
        /// <returns>The active sequence, never null once a world exists.</returns>
        public static AnimationSequence EnsureActive()
        {
            EnsureInitialized();
            IReadOnlyList<AnimationSequence> sequences = Sequences;

            if (activeSequence != null && sequences.Contains(activeSequence))
            {
                SyncServices();
                return activeSequence;
            }

            string? savedId = ProjectManager.CurrentProjectData?.ActiveSequenceId;
            activeSequence = (sequences.FirstOrDefault(sequence => sequence.Id == savedId)
                             ?? sequences.FirstOrDefault()) ?? CreateSequence("Sequence 1", notify: false);
            SyncActiveToProject();
            SyncServices();
            ActiveChanged?.Invoke(activeSequence);
            return activeSequence;
        }

        /// <summary>Creates a sequence and optionally makes it active.</summary>
        /// <param name="name">Optional name; a numbered default is used when null.</param>
        /// <param name="notify">Whether to raise workspace events (false during initial load).</param>
        /// <returns>The new sequence.</returns>
        public static AnimationSequence CreateSequence(string? name, bool notify = true)
        {
            EnsureInitialized();
            List<AnimationSequence> sequences = GetMutableSequences();

            AnimationSequence sequence = new(BuildUniqueName(name))
            {
                WorldRelativePath = WorldManager.CurrentWorld?.File?.RelativePath,
                FramesPerSecond = AnimationSequence.DefaultFramesPerSecond,
                Duration = AnimationSequence.DefaultDuration,
                OutPoint = AnimationSequence.DefaultDuration,
                OutputWidth = 1920,
                OutputHeight = 1080,
            };
            sequence.Normalize();
            sequences.Add(sequence);

            if (notify)
            {
                SetActive(sequence);
                SequencesChanged?.Invoke();
            }
            return sequence;
        }

        /// <summary>Makes a sequence active and remembers the choice in the project file.</summary>
        /// <param name="sequence">Sequence to activate.</param>
        public static void SetActive(AnimationSequence sequence)
        {
            ArgumentNullException.ThrowIfNull(sequence);
            EnsureInitialized();
            if (ReferenceEquals(activeSequence, sequence))
            {
                SyncActiveToProject();
                SyncServices();
                return;
            }

            activeSequence = sequence;
            SyncActiveToProject();
            SyncServices();
            ActiveChanged?.Invoke(sequence);
        }

        /// <summary>Removes a sequence from the project.</summary>
        /// <param name="sequence">Sequence to remove.</param>
        /// <returns>True when it was present.</returns>
        public static bool RemoveSequence(AnimationSequence sequence)
        {
            ArgumentNullException.ThrowIfNull(sequence);
            bool removed = GetMutableSequences().Remove(sequence);
            if (!removed) return false;

            if (ReferenceEquals(activeSequence, sequence))
            {
                activeSequence = GetMutableSequences().FirstOrDefault();
                SyncActiveToProject();
                SyncServices();
                ActiveChanged?.Invoke(activeSequence);
            }
            SequencesChanged?.Invoke();
            return true;
        }

        /// <summary>Renames a sequence.</summary>
        /// <param name="sequence">Sequence to rename.</param>
        /// <param name="name">New name.</param>
        public static void RenameSequence(AnimationSequence sequence, string name)
        {
            ArgumentNullException.ThrowIfNull(sequence);
            string trimmed = string.IsNullOrWhiteSpace(name) ? sequence.Name : name.Trim();
            if (string.Equals(sequence.Name, trimmed, StringComparison.Ordinal)) return;
            sequence.Name = trimmed;
            SequencesChanged?.Invoke();
        }

        /// <summary>Copies a sequence and makes the copy active.</summary>
        /// <param name="source">Sequence to duplicate.</param>
        /// <returns>The new sequence.</returns>
        public static AnimationSequence DuplicateSequence(AnimationSequence source)
        {
            ArgumentNullException.ThrowIfNull(source);
            AnimationSequence copy = source.Clone();
            copy.Id = Guid.CreateVersion7().ToString();
            copy.Name = BuildUniqueName($"{source.Name} Copy");
            GetMutableSequences().Add(copy);
            SetActive(copy);
            SequencesChanged?.Invoke();
            return copy;
        }

        /// <summary>Notifies listeners that sequence content changed outside their own edits.</summary>
        public static void NotifyChanged() => SequencesChanged?.Invoke();

        /// <summary>
        /// Points sequence playback and auto-key at the active sequence and the world it
        /// resolves to. The workspace owns these services instead of the animation view, so
        /// hiding the Animation tab (which unloads its view) cannot stop playback or disarm
        /// recording. Called whenever the active sequence or its world changes.
        /// </summary>
        public static void SyncServices()
        {
            AnimationSequence? target = activeSequence;
            World? targetWorld = target == null ? null : AnimationBinder.ResolveWorld(target);
            if (ReferenceEquals(target, boundServiceSequence) &&
                ReferenceEquals(targetWorld, boundServiceWorld)) return;

            boundServiceSequence = target;
            boundServiceWorld = targetWorld;
            AnimationPlaybackSystem.SetActive(target, targetWorld);
            AnimationRecordService.Configure(target, targetWorld,
                target == null ? null : () => target.Playhead);
        }

        /// <summary>Resolves the world a sequence animates.</summary>
        /// <param name="sequence">Sequence to resolve.</param>
        public static World? ResolveWorld(AnimationSequence sequence) => AnimationBinder.ResolveWorld(sequence);

        /// <summary>Suggests a name for a new sequence.</summary>
        public static string SuggestName()
        {
            int number = GetMutableSequences().Count + 1;
            while (GetMutableSequences().Any(sequence =>
                       string.Equals(sequence.Name, $"Sequence {number}", StringComparison.Ordinal)))
            {
                number++;
            }
            return $"Sequence {number}";
        }

        /// <summary>Clears cached state. Used by tests between offscreen editor instances.</summary>
        public static void ResetForTests()
        {
            if (initialized)
            {
                ProjectManager.ProjectLoaded -= OnProjectChanged;
                ProjectManager.ProjectClosed -= OnProjectChanged;
                WorldManager.WorldsChanged -= OnWorldsChanged;
            }
            scratchSequences.Clear();
            activeSequence = null;
            boundServiceSequence = null;
            boundServiceWorld = null;
            AnimationPlaybackSystem.SetActive(null, null);
            AnimationRecordService.Configure(null, null, null);
            initialized = false;
        }

        private static List<AnimationSequence> GetMutableSequences() =>
            ProjectManager.CurrentProjectData?.Sequences ?? scratchSequences;

        private static void SyncActiveToProject()
        {
            ProjectManager.CurrentProjectData?.ActiveSequenceId = activeSequence?.Id;
        }

        private static string BuildUniqueName(string? requested)
        {
            string baseName = string.IsNullOrWhiteSpace(requested) ? "Sequence" : requested.Trim();
            HashSet<string> used = [.. GetMutableSequences().Select(sequence => sequence.Name)];
            if (!used.Contains(baseName)) return baseName;
            for (int suffix = 2; ; suffix++)
            {
                string candidate = $"{baseName} {suffix}";
                if (!used.Contains(candidate)) return candidate;
            }
        }

        private static void EnsureInitialized()
        {
            if (initialized) return;
            initialized = true;
            ProjectManager.ProjectLoaded += OnProjectChanged;
            ProjectManager.ProjectClosed += OnProjectChanged;
            WorldManager.WorldsChanged += OnWorldsChanged;
        }

        private static void OnProjectChanged()
        {
            activeSequence = null;
            SyncServices();
            ActiveChanged?.Invoke(null);
            SequencesChanged?.Invoke();
        }

        private static void OnWorldsChanged() => SyncServices();
    }
}
