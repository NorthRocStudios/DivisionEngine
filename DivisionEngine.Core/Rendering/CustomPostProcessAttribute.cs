//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
namespace DivisionEngine.Rendering
{
    /// <summary>
    /// Marks a DivisionCompute shader struct or an ECS component class as part of a
    /// custom post-process effect.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The attribute is deliberately used twice:
    /// </para>
    /// <list type="bullet">
    ///   <item>
    ///     On a <c>[Shader]</c> struct with no argument, it marks the shader as a
    ///     custom post-process shader. The shader must declare an <c>Execute</c>
    ///     kernel and the <c>inputTexture</c> / <c>outputTexture</c> resources.
    ///   </item>
    ///   <item>
    ///     On an ECS component class that derives from
    ///     <see cref="DivisionEngine.Components.SDFs.Effects.CustomPostProcessComponent"/>,
    ///     passing the shader type links the component's fields to the shader's
    ///     uniforms.
    ///   </item>
    /// </list>
    /// <para>
    /// Both kinds of script can be authored as normal project script assets. The
    /// editor's script compilation pipeline loads the new types, and DivisionCompute
    /// translates and compiles the shader at runtime - no build step is required.
    /// </para>
    /// <para>
    /// Example component:
    /// <code>
    /// [CustomPostProcess(typeof(LensDistortionShader))]
    /// public class LensDistortion : CustomPostProcessComponent
    /// {
    ///     [Range(0f, 1f)] public float intensity = 0.25f;
    /// }
    /// </code>
    /// </para>
    /// </remarks>
    [AttributeUsage(AttributeTargets.Struct | AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
    public sealed class CustomPostProcessAttribute : Attribute
    {
        /// <summary>
        /// Creates the shader-side marker. Use this constructor on a <c>[Shader]</c> struct.
        /// </summary>
        public CustomPostProcessAttribute()
        {
        }

        /// <summary>
        /// Creates the component-side marker and links it to a shader struct.
        /// </summary>
        /// <param name="shaderType">The <c>[Shader]</c> struct that renders this effect.</param>
        /// <exception cref="ArgumentNullException">When <paramref name="shaderType"/> is null.</exception>
        public CustomPostProcessAttribute(Type shaderType)
        {
            ShaderType = shaderType ?? throw new ArgumentNullException(nameof(shaderType));
        }

        /// <summary>
        /// The shader struct this component drives, or <c>null</c> when the attribute
        /// is applied to a shader.
        /// </summary>
        public Type? ShaderType { get; }

        /// <summary>
        /// Optional name shown in the PostProcessing inspector and the Add Effect menu.
        /// Defaults to a spaced version of the component type name.
        /// </summary>
        public string? DisplayName { get; set; }

        /// <summary>
        /// Optional description shown as a tooltip in the inspector.
        /// </summary>
        public string? Description { get; set; }

        /// <summary>
        /// Optional ordering hint used before a component's per-instance sort order.
        /// Lower values are added closer to the top of the Add Effect menu and sort
        /// earlier among components with the same <c>sortOrder</c>.
        /// </summary>
        public int Order { get; set; }

        /// <summary>
        /// Optional menu path for future grouping, for example <c>"Stylize"</c>.
        /// Currently displayed as a flat list.
        /// </summary>
        public string? MenuPath { get; set; }
    }
}
