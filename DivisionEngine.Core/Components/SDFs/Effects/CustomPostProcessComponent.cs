//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Components.FieldAttributes;
using DivisionEngine.Rendering;

namespace DivisionEngine.Components.SDFs.Effects
{
    /// <summary>
    /// Base class for an ECS component that drives a custom post-process shader.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Give the concrete component a <see cref="CustomPostProcessAttribute"/> that
    /// names its shader, then declare the settings as public fields. Each field is
    /// written to the shader uniform with the same name every frame:
    /// </para>
    /// <code>
    /// [CustomPostProcess(typeof(LensDistortionShader))]
    /// public class LensDistortion : CustomPostProcessComponent
    /// {
    ///     [Range(-0.5f, 0.5f)] public float intensity = 0.15f;
    /// }
    /// </code>
    /// <para>
    /// The base class provides the enabled toggle, the sort order used by the
    /// PostProcessing inspector, and a reflection-based <see cref="Clone"/> so
    /// authoring a new effect only requires declaring its fields.
    /// </para>
    /// </remarks>
    public abstract class CustomPostProcessComponent : IComponent
    {
        /// <summary>
        /// Whether this effect contributes to the post-process chain. Disabled
        /// effects are skipped without compiling their shader.
        /// </summary>
        [Tooltip("Whether this custom post-process effect is applied")]
        public bool enabled = true;

        /// <summary>
        /// Position of this effect in the custom post-process chain. Lower values run
        /// first. Managed by the PostProcessing inspector's up/down controls, but kept
        /// public so effects can be ordered from code or a world file.
        /// </summary>
        [HideInEditor]
        public int sortOrder;

        /// <inheritdoc/>
        public virtual IComponent Clone() => (IComponent)MemberwiseClone();
    }
}
