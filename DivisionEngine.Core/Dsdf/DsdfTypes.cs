//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
namespace DivisionEngine.Dsdf
{
    /// <summary>
    /// Raised when a DSDF document is malformed, unsupported or cannot be written.
    /// </summary>
    public sealed class DsdfFormatException : Exception
    {
        /// <summary>Creates a format exception.</summary>
        /// <param name="message">What is wrong with the document.</param>
        public DsdfFormatException(string message) : base(message) { }

        /// <summary>Creates a format exception with an inner cause.</summary>
        /// <param name="message">What is wrong with the document.</param>
        /// <param name="inner">Underlying parser error.</param>
        public DsdfFormatException(string message, Exception inner) : base(message, inner) { }
    }

    /// <summary>
    /// Hard limits a conforming DSDF reader enforces before allocating or evaluating
    /// anything. These mirror the published format limits and the prototype's
    /// security regression checks.
    /// </summary>
    public static class DsdfLimits
    {
        /// <summary>Largest accepted file, in bytes.</summary>
        public const int MaxFileBytes = 64 * 1024 * 1024;
        /// <summary>Largest accepted node count.</summary>
        public const int MaxNodes = 100_000;
        /// <summary>Largest accepted parameter count on one node.</summary>
        public const int MaxParamsPerNode = 64;
        /// <summary>Largest accepted input count on one node.</summary>
        public const int MaxInputsPerNode = 4_096;
        /// <summary>Largest accepted control count.</summary>
        public const int MaxControls = 1_024;
        /// <summary>Largest accepted material count.</summary>
        public const int MaxMaterials = 1_024;
        /// <summary>Largest total string payload, in bytes.</summary>
        public const int MaxStringBytes = 256 * 1024;
        /// <summary>Maximum JSON/CBOR nesting depth.</summary>
        public const int MaxNestingDepth = 32;
        /// <summary>Maximum fractal iteration count.</summary>
        public const int MaxIterations = 4_096;
        /// <summary>Maximum repetition count (radial) or inverse period bound (cartesian).</summary>
        public const int MaxRepeatCount = 65_536;
        /// <summary>Maximum total parameters in a document.</summary>
        public const int MaxTotalParams = 500_000;
        /// <summary>Maximum total input references in a document.</summary>
        public const int MaxTotalInputs = 500_000;
        /// <summary>Maximum graph depth that may be evaluated.</summary>
        public const int MaxEvalDepth = 4_096;
    }

    /// <summary>
    /// One node of a DSDF graph: an opcode, positional parameters and references to
    /// earlier nodes. The flat, ordered list is what makes cycles unrepresentable.
    /// </summary>
    /// <remarks>Creates a node.</remarks>
    /// <param name="opcode">Unsigned operator opcode.</param>
    /// <param name="parameters">Positional numeric parameters.</param>
    /// <param name="inputs">Indices of earlier nodes used as inputs.</param>
    public sealed class DsdfNode(uint opcode, float[]? parameters = null, int[]? inputs = null)
    {
        /// <summary>Operator opcode, for example <c>0x0001</c> for sphere.</summary>
        public uint Opcode { get; } = opcode;

        /// <summary>Positional numeric parameters, typed by the opcode.</summary>
        public float[] Parameters { get; } = parameters ?? [];

        /// <summary>Input node indices. Every value is lower than this node's index.</summary>
        public int[] Inputs { get; } = inputs ?? [];
    }

    /// <summary>Axis-aligned world-space bounds declared by an asset.</summary>
    /// <remarks>Creates bounds from a minimum and maximum corner.</remarks>
    /// <param name="min">Minimum corner.</param>
    /// <param name="max">Maximum corner.</param>
    public sealed class DsdfBounds(float3 min, float3 max)
    {
        /// <summary>Minimum corner.</summary>
        public float3 Min { get; } = min;

        /// <summary>Maximum corner.</summary>
        public float3 Max { get; } = max;

        /// <summary>Whether all six components are finite.</summary>
        public bool IsFinite =>
            float.IsFinite(Min.x) && float.IsFinite(Min.y) && float.IsFinite(Min.z) &&
            float.IsFinite(Max.x) && float.IsFinite(Max.y) && float.IsFinite(Max.z);

        /// <summary>Whether the minimum corner is component-wise below the maximum.</summary>
        public bool IsOrdered => Min.x <= Max.x && Min.y <= Max.y && Min.z <= Max.z;
    }

    /// <summary>Free-text asset metadata. None of it affects geometry.</summary>
    public sealed class DsdfMetadata
    {
        /// <summary>Asset display name.</summary>
        public string Name { get; set; } = "Untitled";

        /// <summary>Author or studio name.</summary>
        public string Author { get; set; } = string.Empty;

        /// <summary>License identifier or free text.</summary>
        public string License { get; set; } = string.Empty;

        /// <summary>Long description.</summary>
        public string Description { get; set; } = string.Empty;

        /// <summary>Optional source URI or description.</summary>
        public string Source { get; set; } = string.Empty;

        /// <summary>Tool that produced the asset.</summary>
        public string Generator { get; set; } = "Division Engine";

        /// <summary>Optional creation timestamp string.</summary>
        public string Created { get; set; } = string.Empty;

        /// <summary>Free-form tags.</summary>
        public List<string> Tags { get; } = [];
    }

    /// <summary>
    /// A named view onto parameter slots, so a host can expose a parameter panel or
    /// animate a value without editing the graph.
    /// </summary>
    /// <remarks>Creates a control.</remarks>
    /// <param name="name">Display name of the control.</param>
    /// <param name="defaultValue">Value used unless the host overrides it.</param>
    /// <param name="minimum">Suggested lower bound for editors.</param>
    /// <param name="maximum">Suggested upper bound for editors.</param>
    public sealed class DsdfControl(string name, float defaultValue = 0f, float minimum = 0f, float maximum = 1f)
    {

        /// <summary>Control display name.</summary>
        public string Name { get; } = name;

        /// <summary>Default value of the control, baked into the graph by conforming readers.</summary>
        public float DefaultValue { get; set; } = defaultValue;

        /// <summary>Suggested lower bound.</summary>
        public float Minimum { get; set; } = minimum;

        /// <summary>Suggested upper bound.</summary>
        public float Maximum { get; set; } = maximum;

        /// <summary>Parameter slots this control drives.</summary>
        public List<DsdfControlTarget> Targets { get; } = [];
    }

    /// <summary>Reference to one parameter slot: <c>[nodeIndex, paramIndex]</c>.</summary>
    /// <param name="NodeIndex">Index into <see cref="DsdfDocument.Nodes"/>.</param>
    /// <param name="ParamIndex">Index into that node's parameter array.</param>
    public readonly record struct DsdfControlTarget(int NodeIndex, int ParamIndex);

    /// <summary>
    /// A material that geometry can be bound to with a <c>set_material</c> node.
    /// Members are deliberately few: geometry does not churn, material models do.
    /// </summary>
    public sealed class DsdfMaterial
    {
        /// <summary>Material display name.</summary>
        public string Name { get; set; } = "Material";

        /// <summary>Linear RGBA base colour.</summary>
        public float4 BaseColor { get; set; } = new(1f, 1f, 1f, 1f);

        /// <summary>Metallic response, 0 for dielectric.</summary>
        public float Metallic { get; set; }

        /// <summary>Roughness, 0 for mirror smooth.</summary>
        public float Roughness { get; set; } = 1f;

        /// <summary>Scale on the dielectric F0 derived from <see cref="Ior"/>.</summary>
        public float Specular { get; set; } = 1f;

        /// <summary>Index of refraction, which drives dielectric F0 and refraction bending.</summary>
        public float Ior { get; set; } = 1.5f;

        /// <summary>Fraction of light that refracts instead of being shaded as a surface.</summary>
        public float Transmission { get; set; }

        /// <summary>Linear RGBA Beer-Lambert tint of transmitted light.</summary>
        public float4 AbsorptionColor { get; set; } = new(1f, 1f, 1f, 1f);

        /// <summary>Distance at which <see cref="AbsorptionColor"/> is the transmitted colour.</summary>
        public float AbsorptionDistance { get; set; } = 1f;

        /// <summary>Linear RGBA emission colour. Alpha is kept for the editor's colour field.</summary>
        public float4 Emission { get; set; } = new(0f, 0f, 0f, 1f);

        /// <summary>Multiplier on <see cref="Emission"/>.</summary>
        public float EmissionStrength { get; set; } = 1f;

        /// <summary>Scale on normal perturbation from a normal or height texture.</summary>
        public float NormalStrength { get; set; } = 1f;

        /// <summary>Blend between the host's computed ambient occlusion and none.</summary>
        public float Occlusion { get; set; } = 1f;
    }

    /// <summary>
    /// A complete DSDF document: conventions, metadata, materials, controls and one
    /// ordered node graph with a single root.
    /// </summary>
    public sealed class DsdfDocument
    {
        /// <summary>The only v0.1 file format tag.</summary>
        public const string Format = "dsdf";

        /// <summary>Major format version this library implements.</summary>
        public const int CurrentMajor = 0;

        /// <summary>Minor format version this library implements.</summary>
        public const int CurrentMinor = 1;

        /// <summary>Version major read from or written to the document.</summary>
        public int VersionMajor { get; set; } = CurrentMajor;

        /// <summary>Version minor read from or written to the document.</summary>
        public int VersionMinor { get; set; } = CurrentMinor;

        /// <summary>Unit system. v0.1 only defines <c>"m"</c>.</summary>
        public string Units { get; set; } = "m";

        /// <summary>Up axis. v0.1 only defines <c>"+Y"</c>.</summary>
        public string Up { get; set; } = "+Y";

        /// <summary>Free-text metadata.</summary>
        public DsdfMetadata Metadata { get; } = new();

        /// <summary>Optional declared world-space bounds.</summary>
        public DsdfBounds? Bounds { get; set; }

        /// <summary>Materials addressable from <c>set_material</c> nodes.</summary>
        public List<DsdfMaterial> Materials { get; } = [];

        /// <summary>Named parameter views exposed by the asset.</summary>
        public List<DsdfControl> Controls { get; } = [];

        /// <summary>Flat, ordered node list. Inputs always reference earlier nodes.</summary>
        public List<DsdfNode> Nodes { get; } = [];

        /// <summary>Index of the node whose value is the shape.</summary>
        public int Root { get; set; } = -1;

        /// <summary>
        /// Appends a node, checking the operator signature and the SSA input rule.
        /// Intended for tools and tests that build documents in code.
        /// </summary>
        /// <param name="opcode">Operator opcode.</param>
        /// <param name="parameters">Positional parameters.</param>
        /// <param name="inputs">Earlier node indices.</param>
        /// <returns>The index of the appended node.</returns>
        public int Emit(uint opcode, ReadOnlySpan<float> parameters = default, ReadOnlySpan<int> inputs = default)
        {
            if (!DsdfOperators.TryGet(opcode, out DsdfOperatorInfo? info) || info is null)
                throw new DsdfFormatException($"Unknown DSDF opcode 0x{opcode:X4}.");

            float[] paramsCopy = parameters.ToArray();
            int[] inputsCopy = inputs.ToArray();
            if (paramsCopy.Length < info.ParameterCount)
                throw new DsdfFormatException(
                    $"{info.Title}: {paramsCopy.Length} parameters, expected at least {info.ParameterCount}.");
            if (inputsCopy.Length < info.MinInputs || inputsCopy.Length > info.MaxInputs)
                throw new DsdfFormatException(
                    $"{info.Title}: {inputsCopy.Length} inputs, expected {info.MinInputs}..{info.MaxInputs}.");
            foreach (int input in inputsCopy)
                if (input < 0 || input >= Nodes.Count)
                    throw new DsdfFormatException(
                        $"{info.Title}: input {input} does not precede node {Nodes.Count}.");

            Nodes.Add(new DsdfNode(opcode, paramsCopy, inputsCopy));
            return Nodes.Count - 1;
        }

        /// <summary>
        /// Finds the operator metadata for a node, or null for a future opcode.
        /// </summary>
        /// <param name="node">Node to inspect.</param>
        public static DsdfOperatorInfo? Describe(DsdfNode node) =>
            DsdfOperators.TryGet(node.Opcode, out DsdfOperatorInfo? info) ? info : null;
    }
}
