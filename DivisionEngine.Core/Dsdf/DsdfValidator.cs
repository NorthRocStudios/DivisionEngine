//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using System.Text;

namespace DivisionEngine.Dsdf
{
    /// <summary>Outcome of checking a document against the format rules.</summary>
    public sealed class DsdfValidationResult
    {
        internal DsdfValidationResult(List<string> errors, List<string> warnings)
        {
            Errors = errors;
            Warnings = warnings;
        }

        /// <summary>Problems that make the document invalid.</summary>
        public IReadOnlyList<string> Errors { get; }

        /// <summary>Non-fatal notes, such as an unknown operator that will degrade.</summary>
        public IReadOnlyList<string> Warnings { get; }

        /// <summary>True when no errors were found.</summary>
        public bool IsValid => Errors.Count == 0;
    }

    /// <summary>
    /// Structural and security validation for <see cref="DsdfDocument"/> values.
    /// </summary>
    /// <remarks>
    /// The checks mirror the published reader checklist: every count is checked against a
    /// fixed limit before it is used, every input must reference an earlier node, every
    /// parameter must be finite, and a reader must be able to reject a hostile document
    /// without allocating unbounded memory. Unknown opcodes are legal and degrade to a
    /// union of their inputs, but an unknown operator with no inputs is invalid because
    /// there is nothing to fall back to.
    /// </remarks>
    public static class DsdfValidator
    {
        /// <summary>
        /// Checks a document and returns every problem found instead of throwing.
        /// </summary>
        /// <param name="document">Document to check.</param>
        public static DsdfValidationResult Check(DsdfDocument document)
        {
            List<string> errors = [];
            List<string> warnings = [];
            if (document is null)
            {
                errors.Add("The document is null.");
                return new DsdfValidationResult(errors, warnings);
            }

            if (document.VersionMajor != DsdfDocument.CurrentMajor)
                errors.Add($"Unsupported DSDF major version {document.VersionMajor}; " +
                           $"this reader implements {DsdfDocument.CurrentMajor}.{DsdfDocument.CurrentMinor}.");
            if (document.VersionMinor < 0)
                errors.Add("The minor version cannot be negative.");
            if (!string.Equals(document.Units, "m", StringComparison.Ordinal))
                errors.Add($"Unsupported units '{document.Units}'; v0.1 only defines \"m\".");
            if (!string.Equals(document.Up, "+Y", StringComparison.Ordinal))
                errors.Add($"Unsupported up axis '{document.Up}'; v0.1 only defines \"+Y\".");

            if (document.Bounds is { } bounds)
            {
                if (!bounds.IsFinite) errors.Add("Declared bounds contain a non-finite component.");
                else if (!bounds.IsOrdered) errors.Add("Declared bounds minimum is not below the maximum.");
            }

            if (document.Materials.Count > DsdfLimits.MaxMaterials)
                errors.Add($"Material count {document.Materials.Count} exceeds {DsdfLimits.MaxMaterials}.");
            foreach (DsdfMaterial material in document.Materials)
            {
                if (!IsFinite(material.BaseColor) || !IsFinite(material.Emission) ||
                    !IsFinite(material.AbsorptionColor) ||
                    !float.IsFinite(material.Metallic) || !float.IsFinite(material.Roughness) ||
                    !float.IsFinite(material.Specular) || !float.IsFinite(material.Ior) ||
                    !float.IsFinite(material.Transmission) ||
                    !float.IsFinite(material.AbsorptionDistance) ||
                    !float.IsFinite(material.EmissionStrength) ||
                    !float.IsFinite(material.NormalStrength) || !float.IsFinite(material.Occlusion))
                    errors.Add($"Material '{material.Name}' contains a non-finite value.");
            }

            if (document.Controls.Count > DsdfLimits.MaxControls)
                errors.Add($"Control count {document.Controls.Count} exceeds {DsdfLimits.MaxControls}.");
            foreach (DsdfControl control in document.Controls)
            {
                if (!float.IsFinite(control.DefaultValue) || !float.IsFinite(control.Minimum) ||
                    !float.IsFinite(control.Maximum))
                    errors.Add($"Control '{control.Name}' contains a non-finite value.");
                foreach (DsdfControlTarget target in control.Targets)
                {
                    if (target.NodeIndex < 0 || target.NodeIndex >= document.Nodes.Count)
                        errors.Add($"Control '{control.Name}' targets node {target.NodeIndex}, which does not exist.");
                    else if (target.ParamIndex < 0 ||
                             target.ParamIndex >= document.Nodes[target.NodeIndex].Parameters.Length)
                        errors.Add($"Control '{control.Name}' targets a missing parameter on node {target.NodeIndex}.");
                }
            }

            int totalParams = 0;
            int totalInputs = 0;
            int nodeCount = document.Nodes.Count;
            if (nodeCount == 0)
            {
                errors.Add("The document has no nodes.");
                return new DsdfValidationResult(errors, warnings);
            }
            if (nodeCount > DsdfLimits.MaxNodes)
                errors.Add($"Node count {nodeCount} exceeds {DsdfLimits.MaxNodes}.");
            if (document.Root < 0 || document.Root >= nodeCount)
                errors.Add("The root does not reference a node.");

            int[] depth = new int[nodeCount];
            for (int i = 0; i < nodeCount; i++)
            {
                DsdfNode node = document.Nodes[i];
                if (node.Parameters.Length > DsdfLimits.MaxParamsPerNode)
                {
                    errors.Add($"Node {i} has {node.Parameters.Length} parameters, " +
                               $"above the {DsdfLimits.MaxParamsPerNode} limit.");
                    continue;
                }
                if (node.Inputs.Length > DsdfLimits.MaxInputsPerNode)
                {
                    errors.Add($"Node {i} has {node.Inputs.Length} inputs, " +
                               $"above the {DsdfLimits.MaxInputsPerNode} limit.");
                    continue;
                }

                foreach (float parameter in node.Parameters)
                {
                    if (!float.IsFinite(parameter))
                    {
                        errors.Add($"Node {i} ({DsdfOperators.Describe(node.Opcode)}) has a non-finite parameter.");
                        break;
                    }
                }

                foreach (int input in node.Inputs)
                {
                    if (input < 0 || input >= i)
                    {
                        errors.Add($"Node {i} ({DsdfOperators.Describe(node.Opcode)}) references input {input}, " +
                                   "which is not an earlier node.");
                        break;
                    }
                }

                totalParams += node.Parameters.Length;
                totalInputs += node.Inputs.Length;
                if (totalParams > DsdfLimits.MaxTotalParams || totalInputs > DsdfLimits.MaxTotalInputs)
                {
                    errors.Add("The document exceeds the total parameter/input budget.");
                    break;
                }

                if (!DsdfOperators.TryGet(node.Opcode, out DsdfOperatorInfo? info) || info is null)
                {
                    if (node.Inputs.Length == 0)
                        errors.Add($"Node {i}: unknown opcode 0x{node.Opcode:X4} has no inputs to degrade to.");
                    else
                        warnings.Add($"Node {i}: unknown opcode 0x{node.Opcode:X4}; " +
                                     "it will be evaluated as a conservative union of its inputs.");
                    CheckDepth(depth, i, node.Inputs);
                    continue;
                }

                if (node.Parameters.Length < info.ParameterCount)
                    errors.Add($"Node {i} ({info.Name}) has {node.Parameters.Length} parameters, " +
                               $"expected at least {info.ParameterCount}.");
                else if (node.Parameters.Length > info.ParameterCount)
                    warnings.Add($"Node {i} ({info.Name}) has {node.Parameters.Length - info.ParameterCount} " +
                                 "extra trailing parameters; they are ignored.");
                if (node.Inputs.Length < info.MinInputs || node.Inputs.Length > info.MaxInputs)
                    errors.Add($"Node {i} ({info.Name}) has {node.Inputs.Length} inputs, " +
                               $"expected {info.MinInputs}..{info.MaxInputs}.");
                CheckOperatorBudget(i, node, info, errors);
                CheckDepth(depth, i, node.Inputs);
            }

            if (errors.Count == 0 && document.Root >= 0 && document.Root < nodeCount &&
                depth[document.Root] > DsdfLimits.MaxEvalDepth)
                errors.Add($"Graph depth {depth[document.Root]} exceeds the {DsdfLimits.MaxEvalDepth} limit.");

            long stringBytes = CountStringBytes(document);
            if (stringBytes > DsdfLimits.MaxStringBytes)
                errors.Add($"Document text payload {stringBytes} bytes exceeds {DsdfLimits.MaxStringBytes}.");

            return new DsdfValidationResult(errors, warnings);
        }

        /// <summary>
        /// Validates a document and throws when it is malformed.
        /// </summary>
        /// <param name="document">Document to validate.</param>
        /// <exception cref="DsdfFormatException">The document is invalid.</exception>
        public static void Validate(DsdfDocument document)
        {
            DsdfValidationResult result = Check(document);
            if (!result.IsValid)
                throw new DsdfFormatException(
                    "Invalid DSDF document: " + string.Join(" ", result.Errors));
        }

        private static void CheckDepth(int[] depth, int index, int[] inputs)
        {
            int maximum = 0;
            foreach (int input in inputs)
                if (input >= 0 && input < index && depth[input] + 1 > maximum)
                    maximum = depth[input] + 1;
            depth[index] = maximum;
        }

        private static void CheckOperatorBudget(int index, DsdfNode node, DsdfOperatorInfo info,
            List<string> errors)
        {
            switch (node.Opcode)
            {
                case DsdfOpcode.Mandelbulb:
                    CheckIterations(index, info, node.Parameters, 1, errors);
                    break;
                case DsdfOpcode.MengerSponge:
                    CheckIterations(index, info, node.Parameters, 2, errors);
                    break;
                case DsdfOpcode.Mandelbox:
                    CheckIterations(index, info, node.Parameters, 3, errors);
                    break;
                case DsdfOpcode.RepeatCartesian:
                {
                    for (int i = 0; i < Math.Min(3, node.Parameters.Length); i++)
                    {
                        float period = node.Parameters[i];
                        if (period != 0f && MathF.Abs(period) < 1f / DsdfLimits.MaxRepeatCount)
                            errors.Add($"Node {index} ({info.Name}): period {period} implies too many copies.");
                    }
                    break;
                }
                case DsdfOpcode.RepeatRadial:
                {
                    if (node.Parameters.Length > 0 &&
                        MathF.Abs(node.Parameters[0]) > DsdfLimits.MaxRepeatCount)
                        errors.Add($"Node {index} ({info.Name}): radial repeat count exceeds the limit.");
                    break;
                }
            }
        }

        private static void CheckIterations(int index, DsdfOperatorInfo info, float[] parameters,
            int parameterIndex, List<string> errors)
        {
            if (parameterIndex >= parameters.Length) return;
            float iterations = parameters[parameterIndex];
            if (!float.IsFinite(iterations) || iterations > DsdfLimits.MaxIterations)
                errors.Add($"Node {index} ({info.Name}): iteration count {iterations} exceeds the limit.");
        }

        private static bool IsFinite(float4 value) =>
            float.IsFinite(value.x) && float.IsFinite(value.y) &&
            float.IsFinite(value.z) && float.IsFinite(value.w);

        private static long CountStringBytes(DsdfDocument document)
        {
            long total = Encoding.UTF8.GetByteCount(document.Metadata.Name)
                         + Encoding.UTF8.GetByteCount(document.Metadata.Author)
                         + Encoding.UTF8.GetByteCount(document.Metadata.License)
                         + Encoding.UTF8.GetByteCount(document.Metadata.Description)
                         + Encoding.UTF8.GetByteCount(document.Metadata.Source)
                         + Encoding.UTF8.GetByteCount(document.Metadata.Generator)
                         + Encoding.UTF8.GetByteCount(document.Metadata.Created);
            foreach (string tag in document.Metadata.Tags) total += Encoding.UTF8.GetByteCount(tag);
            foreach (DsdfMaterial material in document.Materials)
            {
                total += Encoding.UTF8.GetByteCount(material.Name);
            }
            foreach (DsdfControl control in document.Controls)
                total += Encoding.UTF8.GetByteCount(control.Name);
            return total;
        }
    }
}
