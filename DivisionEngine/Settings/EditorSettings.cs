//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Settings;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace DivisionEngine.Editor.Settings
{
    /// <summary>
    /// Holds all the Division editor settings.
    /// </summary>
    internal class EditorSettings : BaseSettings
    {
        private static EditorSettings? instance;

        /// <summary>
        /// Gets the singleton instance of the editor settings, loading it from disk if it does not already exist.
        /// </summary>
        /// <remarks>This property ensures that only one instance of the editor settings is used
        /// throughout the application. The instance is initialized lazily and is loaded from persistent storage when
        /// first accessed.
        /// </remarks>
        [JsonIgnore]
        public static EditorSettings Instance
        {
            get
            {
                // Try to load from disk, or create new if doesn't exist
                instance ??= SettingsManager.GetSettings<EditorSettings>();
                return instance;
            }
        }

        /// <summary>
        /// Editor settings file identifier.
        /// </summary>
        public override string ID => "EditorSettings";

        // Load will happen through SettingsManager
        public EditorSettings() { }

        protected override void InitializeDefaults()
        {
            AutoSave = true;
            AutoSaveInterval = 120;
            RecentProjects = [];
            MaxRecentProjects = 10;
        }

        [JsonIgnore]
        public bool AutoSave
        {
            get => Get(nameof(AutoSave), true);
            set => Set(nameof(AutoSave), value);
        }

        [JsonIgnore]
        public int AutoSaveInterval
        {
            get => Get(nameof(AutoSaveInterval), 120);
            set => Set(nameof(AutoSaveInterval), value);
        }

        [JsonIgnore]
        public List<string> RecentProjects
        {
            get => Get(nameof(RecentProjects), new List<string>());
            set => Set(nameof(RecentProjects), value);
        }

        [JsonIgnore]
        public int MaxRecentProjects
        {
            get => Get(nameof(MaxRecentProjects), 20);
            set => Set(nameof(MaxRecentProjects), value);
        }

        /// <summary>
        /// Cache compiled shader bytecode on disk so shaders only have to be compiled
        /// once. Disabling it makes every launch pay the full compile again.
        /// </summary>
        [JsonIgnore]
        public bool ShaderCacheEnabled
        {
            get => Get(nameof(ShaderCacheEnabled), true);
            set => Set(nameof(ShaderCacheEnabled), value);
        }

        /// <summary>
        /// Precompile every shader into the cache on a background thread after the
        /// first frame, so later launches start without compiling anything.
        /// </summary>
        [JsonIgnore]
        public bool PrecompileShadersInBackground
        {
            get => Get(nameof(PrecompileShadersInBackground), true);
            set => Set(nameof(PrecompileShadersInBackground), value);
        }

        /// <summary>
        /// Build the optimized variant of the exact SDF raymarch shader in the background
        /// and swap it in when it finishes. The fast variant renders in the meantime.
        /// That background build costs minutes of CPU and several GB of D3DCompiler memory
        /// every time the shader changes, so it is off by default; enable it for a final
        /// build or while profiling.
        /// </summary>
        [JsonIgnore]
        public bool OptimizeSdfShaderInBackground
        {
            get => Get(nameof(OptimizeSdfShaderInBackground), false);
            set => Set(nameof(OptimizeSdfShaderInBackground), value);
        }

        /// <summary>
        /// Return the animation playhead to the sequence's in point when playback stops.
        /// This is the conventional NLE behaviour: Stop rewinds, Pause keeps the position.
        /// </summary>
        [JsonIgnore]
        public bool ResetPlayheadOnStop
        {
            get => Get(nameof(ResetPlayheadOnStop), true);
            set => Set(nameof(ResetPlayheadOnStop), value);
        }

        // Implement for editor later:

        //[JsonIgnore]
        //public double MainWindowWidth
        //{
        //    get => Get(nameof(MainWindowWidth), 1280.0);
        //    set => Set(nameof(MainWindowWidth), value);
        //}

        //[JsonIgnore]
        //public double MainWindowHeight
        //{
        //    get => Get(nameof(MainWindowHeight), 720.0);
        //    set => Set(nameof(MainWindowHeight), value);
        //}

        //[JsonIgnore]
        //public bool MainWindowMaximized
        //{
        //    get => Get(nameof(MainWindowMaximized), false);
        //    set => Set(nameof(MainWindowMaximized), value);
        //}

        /// <summary>
        /// Show the semi-transparent editor gridlines in the environment window.
        /// </summary>
        [JsonIgnore]
        public bool ShowGridLines
        {
            get => Get(nameof(ShowGridLines), false);
            set => Set(nameof(ShowGridLines), value);
        }

        /// <summary>
        /// Plane the editor gridlines are drawn on: 0 = XZ, 1 = XY, 2 = YZ.
        /// </summary>
        [JsonIgnore]
        public int GridPlane
        {
            get => Get(nameof(GridPlane), 0);
            set => Set(nameof(GridPlane), value);
        }

        [JsonIgnore]
        public float EditorHandleScale
        {
            get => Get(nameof(EditorHandleScale), 0.2f);
            set => Set(nameof(EditorHandleScale), value);
        }

        //[JsonIgnore]
        //public string Theme
        //{
        //    get => Get(nameof(Theme), "Dark");
        //    set => Set(nameof(Theme), value);
        //}

        //[JsonIgnore]
        //public double FontSize
        //{
        //    get => Get(nameof(FontSize), 11.0);
        //    set => Set(nameof(FontSize), value);
        //}

        //[JsonIgnore]
        //public bool ShowWelcomeScreen
        //{
        //    get => Get(nameof(ShowWelcomeScreen), true);
        //    set => Set(nameof(ShowWelcomeScreen), value);
        //}

        // Helper methods
        public void AddRecentProject(string path)
        {
            List<string> recent = RecentProjects; // This calls the getter
            recent.Remove(path);
            recent.Insert(0, path);

            if (recent.Count > MaxRecentProjects)
                recent.RemoveRange(MaxRecentProjects, recent.Count - MaxRecentProjects);
            
            RecentProjects = recent; // This calls the setter and marks dirty
        }

        public void ClearRecentProjects()
        {
            RecentProjects = []; // This calls the setter and marks dirty
        }

        /// <summary>
        /// Initializes the editor settings and enforces minimum and maximum values for configuration properties.
        /// </summary>
        /// <remarks>This method ensures that the FontSize, MaxRecentProjects, and AutoSaveInterval
        /// properties remain within their valid ranges. It is typically called during the loading process to guarantee
        /// that settings are consistent and within supported limits.</remarks>
        public override void OnLoad()
        {
            if (MaxRecentProjects < 5) MaxRecentProjects = 5;
            if (AutoSaveInterval < 30) AutoSaveInterval = 30;
            if (GridPlane < 0 || GridPlane > 2) GridPlane = 0;
        }
    }
}
