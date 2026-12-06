//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Projects;
using DivisionEngine.Settings;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace DivisionEngine.Editor.Settings
{
    /// <summary>
    /// User-level storage for named custom editor layouts. These live beside the other
    /// editor settings rather than in a project, so a layout a user builds once is
    /// available in every project.
    /// </summary>
    internal sealed class LayoutSettings : BaseSettings
    {
        private static LayoutSettings? instance;

        /// <summary>Loads the custom layouts from disk on first use.</summary>
        [JsonIgnore]
        public static LayoutSettings Instance => instance ??= SettingsManager.GetSettings<LayoutSettings>();

        /// <summary>Settings file identifier (AppData/Roaming/DivisionEngine/EditorLayouts.json).</summary>
        public override string ID => "EditorLayouts";

        /// <summary>Creates the settings object; values are loaded through <see cref="SettingsManager"/>.</summary>
        public LayoutSettings()
        {
        }

        /// <summary>Named custom layouts saved by the user.</summary>
        [JsonIgnore]
        public List<CustomLayoutData> CustomLayouts
        {
            get => Get(nameof(CustomLayouts), new List<CustomLayoutData>());
            set => Set(nameof(CustomLayouts), value);
        }
    }

    /// <summary>Serialized form of one custom layout.</summary>
    public sealed class CustomLayoutData
    {
        /// <summary>User-visible name of the layout.</summary>
        public string Name { get; set; } = string.Empty;

        /// <summary>The saved dock tree and any floating tab groups.</summary>
        public EditorLayoutData Layout { get; set; } = new();
    }
}
