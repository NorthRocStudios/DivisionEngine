//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.MathLib;
using System.Text.Json.Serialization;

namespace DivisionEngine.Settings
{
    /// <summary>
    /// DXC optimization level used for engine shader compilation.
    /// </summary>
    public enum DxcOptimizationLevel
    {
        /// <summary>Disable optimizations (<c>-Od</c>): fastest compile, for shader iteration.</summary>
        Od = 0,
        /// <summary>DXC optimization level 1 (<c>-O1</c>).</summary>
        O1 = 1,
        /// <summary>DXC optimization level 2 (<c>-O2</c>), the engine default.</summary>
        O2 = 2,
        /// <summary>DXC optimization level 3 (<c>-O3</c>).</summary>
        O3 = 3,
    }

    /// <summary>
    /// Selects the self-ambient-occlusion estimator used by the exact SDF renderer.
    /// Inter-object occlusion always uses the second-closest-object estimate.
    /// </summary>
    public enum SelfAoMode
    {
        /// <summary>No self occlusion; materials still receive inter-object AO.</summary>
        Off = 0,
        /// <summary>Cheap SDF samples along the shading normal.</summary>
        SdfSamples = 1,
        /// <summary>Short hemisphere ray marches against the hit object only.</summary>
        Raymarch = 2,
    }

    /// <summary>
    /// Stores all common settings for the Division Engine.
    /// </summary>
    public class EngineSettings : BaseSettings
    {
        private static EngineSettings? instance;

        /// <summary>
        /// Gets the singleton instance of the engine settings used to configure the application.
        /// </summary>
        /// <remarks>Accessing this property ensures that only one instance of the engine settings is
        /// created and used throughout the application's lifetime. The settings are retrieved via the settings manager,
        /// which may load them from a configuration file or other persistent storage. This property is thread-safe and
        /// intended for global access to engine configuration.</remarks>
        [JsonIgnore]
        public static EngineSettings Instance
        {
            get
            {
                instance ??= SettingsManager.GetSettings<EngineSettings>();
                return instance;
            }
        }

        /// <summary>
        /// Engine settings file identifier.
        /// </summary>
        public override string ID => "EngineSettings";

        // Load will happen through SettingsManager
        public EngineSettings() { }

        protected override void InitializeDefaults()
        {
            ResolutionWidth = 1920;
            ResolutionHeight = 1080;
            Fullscreen = false;
            VSync = true;
            MaxFPS = 0;
            MouseSensitivity = 0.5f;

            AutoRecompileOnScriptChange = true;
            ReloadWorldOnRecompile = true;

            ShaderOptimizationLevel = DxcOptimizationLevel.O2;
            ShaderModel = DivisionShaderModel.Model6_0;
            DsdfSubBounds = true;
        }

        [JsonIgnore]
        public int ResolutionWidth
        {
            get => Get(nameof(ResolutionWidth), 1920);
            set => Set(nameof(ResolutionWidth), value);
        }

        [JsonIgnore]
        public int ResolutionHeight
        {
            get => Get(nameof(ResolutionHeight), 1080);
            set => Set(nameof(ResolutionHeight), value);
        }

        [JsonIgnore]
        public bool Fullscreen
        {
            get => Get(nameof(Fullscreen), false);
            set => Set(nameof(Fullscreen), value);
        }

        [JsonIgnore]
        public bool VSync
        {
            get => Get(nameof(VSync), true);
            set => Set(nameof(VSync), value);
        }

        [JsonIgnore]
        public bool CheckerboardRendering
        {
            get => Get(nameof(CheckerboardRendering), true);
            set => Set(nameof(CheckerboardRendering), value);
        }

        /// <summary>
        /// Uses graph-derived conservative sub-bounds to cull uncertified DSDF instances
        /// from visibility rays. On by default; the candidate-mask consumer and the
        /// bounds overlay both follow this setting. Certified exact-union leaf masks are
        /// independent and unaffected.
        /// </summary>
        [JsonIgnore]
        public bool DsdfSubBounds
        {
            get => Get(nameof(DsdfSubBounds), true);
            set => Set(nameof(DsdfSubBounds), value);
        }

        /// <summary>
        /// DXC optimization level used when compiling engine shaders. O2 is the default;
        /// Od gives the shortest compile and O3 is the most aggressive. The optimization
        /// level mainly changes compile time and bytecode (see the benchmark report).
        /// </summary>
        [JsonIgnore]
        public DxcOptimizationLevel ShaderOptimizationLevel
        {
            get => (DxcOptimizationLevel)Get(nameof(ShaderOptimizationLevel), (int)DxcOptimizationLevel.O2);
            set => Set(nameof(ShaderOptimizationLevel), (int)value);
        }

        /// <summary>
        /// Shader model (and compute profile) used for engine shader compilation. The
        /// default 6.0 is supported by every Direct3D 12 device; higher models unlock
        /// newer instructions and should be chosen from the editor's supported list.
        /// </summary>
        [JsonIgnore]
        public DivisionShaderModel ShaderModel
        {
            get => (DivisionShaderModel)Get(nameof(ShaderModel), (int)DivisionShaderModel.Model6_0);
            set => Set(nameof(ShaderModel), (int)value);
        }

        /// <summary>
        /// Self-ambient-occlusion estimator. AO strength, range and falloff are still
        /// per-material; this only chooses how the object's own occluders are sampled.
        /// </summary>
        [JsonIgnore]
        public SelfAoMode SelfAmbientOcclusionMode
        {
            get => (SelfAoMode)Get(nameof(SelfAmbientOcclusionMode), (int)SelfAoMode.SdfSamples);
            set => Set(nameof(SelfAmbientOcclusionMode), (int)value);
        }

        [JsonIgnore]
        public int MaxFPS
        {
            get => Get(nameof(MaxFPS), 0);
            set => Set(nameof(MaxFPS), value);
        }

        [JsonIgnore]
        public float MouseSensitivity
        {
            get => Get(nameof(MouseSensitivity), 1f);
            set => Set(nameof(MouseSensitivity), math.clamp(value, 0.01f, 20f));
        }

        [JsonIgnore]
        public bool AutoRecompileOnScriptChange
        {
            get => Get(nameof(AutoRecompileOnScriptChange), true);
            set => Set(nameof(AutoRecompileOnScriptChange), value);
        }

        [JsonIgnore]
        public bool ReloadWorldOnRecompile
        {
            get => Get(nameof(ReloadWorldOnRecompile), true);
            set => Set(nameof(ReloadWorldOnRecompile), value);
        }

        // Ideas for later:

        //[JsonIgnore]
        //public int MaxRaySteps
        //{
        //    get => Get(nameof(MaxRaySteps), 128);
        //    set => Set(nameof(MaxRaySteps), value);
        //}

        //[JsonIgnore]
        //public int ShadowQuality
        //{
        //    get => Get(nameof(ShadowQuality), 2);
        //    set => Set(nameof(ShadowQuality), math.clamp(value, 0, 2));
        //}

        //[JsonIgnore]
        //public float RenderScale
        //{
        //    get => Get(nameof(RenderScale), 1.0f);
        //    set => Set(nameof(RenderScale), math.clamp(value, 0.25f, 2.0f));
        //}

        //[JsonIgnore]
        //public float MasterVolume
        //{
        //    get => Get(nameof(MasterVolume), 1.0f);
        //    set => Set(nameof(MasterVolume), math.clamp(value, 0f, 1f));
        //}

        //[JsonIgnore]
        //public float MusicVolume
        //{
        //    get => Get(nameof(MusicVolume), 0.8f);
        //    set => Set(nameof(MusicVolume), math.clamp(value, 0f, 1f));
        //}

        //[JsonIgnore]
        //public float SFXVolume
        //{
        //    get => Get(nameof(SFXVolume), 1.0f);
        //    set => Set(nameof(SFXVolume), math.clamp(value, 0f, 1f));
        //}

        //[JsonIgnore]
        //public bool InvertY
        //{
        //    get => Get(nameof(InvertY), false);
        //    set => Set(nameof(InvertY), value);
        //}

        //[JsonIgnore]
        //public Dictionary<string, string> KeyBindings
        //{
        //    get => Get(nameof(KeyBindings), new Dictionary<string, string>());
        //    set => Set(nameof(KeyBindings), value);
        //}

        //[JsonIgnore]
        //public string Language
        //{
        //    get => Get(nameof(Language), "en-US");
        //    set => Set(nameof(Language), value);
        //}

        //[JsonIgnore]
        //public bool ShowTutorials
        //{
        //    get => Get(nameof(ShowTutorials), true);
        //    set => Set(nameof(ShowTutorials), value);
        //}

        /// <summary>
        /// Ensures that the resolution width and height meet the minimum required values when the component is loaded.
        /// </summary>
        /// <remarks>This method is typically called during the component's initialization process to
        /// enforce minimum resolution constraints. Setting the resolution to at least 640x480 pixels may be necessary
        /// for correct rendering or to meet application requirements.</remarks>
        public override void OnLoad()
        {
            if (ResolutionWidth < 640) ResolutionWidth = 640;
            if (ResolutionHeight < 480) ResolutionHeight = 480;
            if (!Enum.IsDefined(ShaderOptimizationLevel)) ShaderOptimizationLevel = DxcOptimizationLevel.O2;
            if (!Enum.IsDefined(ShaderModel)) ShaderModel = DivisionShaderModel.Model6_0;

        }
    }
}
