//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Editor.Settings;
using DivisionEngine.Projects;
using DivisionEngine.Settings;
using System;
using System.Collections.Generic;
using System.Linq;

namespace DivisionEngine.Editor.Windowing
{
    /// <summary>One named custom layout held in memory.</summary>
    /// <remarks>Creates an entry around a captured layout.</remarks>
    public sealed class CustomLayoutEntry(string name, EditorLayoutData layout)
    {

        /// <summary>User-visible name of the layout.</summary>
        public string Name { get; } = name;

        /// <summary>The captured dock tree and floating groups.</summary>
        public EditorLayoutData Layout { get; } = layout;

        /// <summary>Creates a deep copy, so callers cannot mutate stored data.</summary>
        public CustomLayoutEntry Clone() => new(Name, Layout.Clone());

        /// <summary>Converts the entry to its settings-file form.</summary>
        public CustomLayoutData ToData() => new()
        {
            Name = Name,
            Layout = Layout.Clone(),
        };
    }

    /// <summary>
    /// Named user layouts. Layouts are stored in <see cref="LayoutSettings"/> (a
    /// user-level settings file) rather than in the project, and every accessor returns
    /// deep copies so applying a custom layout can never mutate the saved definition.
    /// </summary>
    public sealed class CustomLayoutStore
    {
        /// <summary>Longest accepted layout name.</summary>
        public const int MaxNameLength = 48;

        private static CustomLayoutStore? editorInstance;

        private readonly List<CustomLayoutEntry> entries = [];
        private readonly Action<IReadOnlyList<CustomLayoutEntry>>? persist;

        /// <summary>
        /// Creates a store. The optional <paramref name="persist"/> callback runs after
        /// every successful save or delete; production passes a callback that writes the
        /// user settings file, while tests can leave it null to stay in memory.
        /// </summary>
        public CustomLayoutStore(IEnumerable<CustomLayoutData>? initial = null,
            Action<IReadOnlyList<CustomLayoutEntry>>? persist = null)
        {
            this.persist = persist;
            foreach (CustomLayoutData data in initial ?? [])
                AddLoadedEntry(data);
        }

        /// <summary>The store backed by the user's editor layout settings.</summary>
        public static CustomLayoutStore Editor => editorInstance ??= CreateEditorStore();

        /// <summary>Saved layout names in case-insensitive alphabetical order.</summary>
        public IReadOnlyList<string> Names => [.. entries
            .Select(entry => entry.Name)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)];

        /// <summary>Number of saved layouts.</summary>
        public int Count => entries.Count;

        /// <summary>True when a layout with this name (ignoring case) exists.</summary>
        public bool Contains(string? name)
        {
            string normalized = NormalizeName(name);
            return normalized.Length > 0 && FindEntry(normalized) != null;
        }

        /// <summary>Copies a saved layout's data for applying.</summary>
        /// <returns>False when no layout has that name.</returns>
        public bool TryGetLayout(string? name, out EditorLayoutData layout)
        {
            CustomLayoutEntry? entry = FindEntry(NormalizeName(name));
            if (entry == null)
            {
                layout = new EditorLayoutData();
                return false;
            }

            layout = entry.Layout.Clone();
            return true;
        }

        /// <summary>
        /// Saves the current layout under a name. When <paramref name="overwrite"/> is
        /// false a duplicate name is reported through <paramref name="error"/>.
        /// </summary>
        public bool TrySave(string? name, EditorLayoutData layout, bool overwrite, out string? error)
        {
            error = ValidateName(name);
            if (error != null) return false;
            if (layout == null)
            {
                error = "There is no layout to save.";
                return false;
            }

            string normalized = NormalizeName(name);
            int index = FindIndex(normalized);
            if (index >= 0 && !overwrite)
            {
                error = $"A layout named \"{normalized}\" already exists.";
                return false;
            }

            CustomLayoutEntry entry = new(normalized, layout.Clone());
            if (index >= 0) entries[index] = entry;
            else entries.Add(entry);

            Persist();
            return true;
        }

        /// <summary>Deletes a saved layout.</summary>
        /// <returns>True when a layout was removed.</returns>
        public bool TryDelete(string? name)
        {
            int index = FindIndex(NormalizeName(name));
            if (index < 0) return false;
            entries.RemoveAt(index);
            Persist();
            return true;
        }

        /// <summary>Trims a name and collapses runs of spaces.</summary>
        public static string NormalizeName(string? name)
        {
            string trimmed = (name ?? string.Empty).Trim();
            if (trimmed.Length == 0) return string.Empty;

            System.Text.StringBuilder builder = new(trimmed.Length);
            bool lastWasSpace = false;
            foreach (char character in trimmed)
            {
                if (character == ' ')
                {
                    if (lastWasSpace) continue;
                    lastWasSpace = true;
                }
                else lastWasSpace = false;
                builder.Append(character);
            }
            return builder.ToString();
        }

        /// <summary>Validates a name the user is about to save.</summary>
        /// <returns>An explanation when invalid; null when the name is usable.</returns>
        public static string? ValidateName(string? name)
        {
            string? storedError = ValidateStoredName(name);
            if (storedError != null) return storedError;

            string normalized = NormalizeName(name);
            if (EditorLayoutPresets.All.Any(preset =>
                    string.Equals(preset.Name, normalized, StringComparison.OrdinalIgnoreCase)))
                return $"\"{normalized}\" is a built-in layout name. Choose a different name.";
            return null;
        }

        /// <summary>Serializable snapshot used by the settings file and by tests.</summary>
        internal List<CustomLayoutData> Snapshot() => [.. entries.Select(entry => entry.ToData())];

        private static CustomLayoutStore CreateEditorStore()
        {
            LayoutSettings settings = LayoutSettings.Instance;
            return new CustomLayoutStore(settings.CustomLayouts, snapshot =>
            {
                settings.CustomLayouts = [.. snapshot.Select(entry => entry.ToData())];
                SettingsManager.SaveSettings(settings);
            });
        }

        private static string? ValidateStoredName(string? name)
        {
            string trimmed = (name ?? string.Empty).Trim();
            if (trimmed.Length == 0) return "Enter a layout name.";
            if (trimmed.Length > MaxNameLength)
                return $"Layout names can be at most {MaxNameLength} characters.";
            if (trimmed.Any(char.IsControl))
                return "Layout names cannot contain line breaks or control characters.";
            return null;
        }

        private void AddLoadedEntry(CustomLayoutData data)
        {
            if (data == null || data.Layout == null) return;
            if (ValidateStoredName(data.Name) != null) return;

            string normalized = NormalizeName(data.Name);
            CustomLayoutEntry entry = new(normalized, data.Layout.Clone());
            int index = FindIndex(normalized);
            if (index >= 0) entries[index] = entry;
            else entries.Add(entry);
        }

        private CustomLayoutEntry? FindEntry(string name)
        {
            if (name.Length == 0) return null;
            return entries.FirstOrDefault(entry =>
                string.Equals(entry.Name, name, StringComparison.OrdinalIgnoreCase));
        }

        private int FindIndex(string name)
        {
            if (name.Length == 0) return -1;
            return entries.FindIndex(entry =>
                string.Equals(entry.Name, name, StringComparison.OrdinalIgnoreCase));
        }

        private void Persist()
        {
            if (persist == null) return;
            persist([.. entries.Select(entry => entry.Clone())]);
        }
    }
}
