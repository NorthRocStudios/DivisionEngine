//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Dsdf;
using DivisionEngine.Nodes.Sdf;
using System.Globalization;
using System.Reflection;

namespace DivisionEngine.Nodes.Geometry
{
    /// <summary>
    /// Marks a node type as the editor representation of one DSDF operator. The node
    /// registry uses this attribute to derive the add-node menu path, description and icon
    /// from the published operator table, so a node class only has to name its opcode.
    /// </summary>
    [AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
    public sealed class DsdfOperatorAttribute : Attribute
    {
        /// <summary>Creates the attribute for an operator opcode.</summary>
        /// <param name="opcode">Permanent DSDF opcode implemented by the node type.</param>
        public DsdfOperatorAttribute(uint opcode) => Opcode = opcode;

        /// <summary>Permanent DSDF opcode implemented by the node type.</summary>
        public uint Opcode { get; }
    }

    /// <summary>
    /// Contract the DSDF graph converter needs from a geometry node: one opcode, one
    /// parameter port per published parameter group, shape input ports, and the ability
    /// to load or collect positional parameters.
    /// </summary>
    public interface IDsdfGeometryNode
    {
        /// <summary>Permanent DSDF opcode implemented by this node.</summary>
        uint Opcode { get; }

        /// <summary>
        /// Opcode actually written on export. Usually the same as <see cref="Opcode"/>, but
        /// merged editor nodes can select between equivalent DSDF operators.
        /// </summary>
        uint ExportOpcode { get; }

        /// <summary>Published operator metadata.</summary>
        DsdfOperatorInfo Operator { get; }

        /// <summary>One port per parameter group, in operator table order.</summary>
        IReadOnlyList<NodePort> ParameterPorts { get; }

        /// <summary>Ports that accept child SDF shapes.</summary>
        IReadOnlyList<NodePort> ShapeInputPorts { get; }

        /// <summary>
        /// Reads the node's current parameter values into the operator's positional
        /// parameter array. Connected parameter ports are resolved through
        /// <paramref name="resolveConnected"/> so numeric node values are baked into the
        /// exported constants.
        /// </summary>
        /// <param name="resolveConnected">Evaluates the value feeding a connected port.</param>
        float[] CollectParameters(Func<NodePort, object?> resolveConnected);

        /// <summary>Loads parameter values into the node's port defaults.</summary>
        /// <param name="parameters">Positional parameter array from a document.</param>
        void ApplyParameters(ReadOnlySpan<float> parameters);

        /// <summary>
        /// Returns the parameter port that owns a positional parameter slot, when the
        /// slot is a standalone float. Controls can only drive such slots.
        /// </summary>
        /// <param name="parameterSlot">Positional parameter index.</param>
        NodePort? GetParameterPort(int parameterSlot);

        /// <summary>Applies material properties to a material-binding node.</summary>
        /// <param name="materialIndex">Material index.</param>
        /// <param name="material">Material description from the document.</param>
        void ApplyMaterial(int materialIndex, DsdfMaterial material);
    }

    /// <summary>
    /// Base class for the editor node that represents one DSDF operator. The constructor
    /// builds typed parameter ports from <see cref="DsdfOperators"/> and the shape input
    /// ports from the operator signature, so every geometry node has exactly the same
    /// surface as the file format.
    /// </summary>
    /// <remarks>
    /// Evaluation produces an <see cref="SdfShape"/> closure tree that uses the same
    /// formulas as the document evaluator. That keeps a live preview and a written
    /// <c>.dsdf</c> file in agreement; the graph converter bakes constants and shape
    /// inputs into the flat document form.
    /// </remarks>
    public abstract class DsdfGeometryNode : Node, IDsdfGeometryNode
    {
        private readonly List<NodePort> parameterPorts = [];
        private readonly List<NodePort> shapeInputPorts = [];
        private readonly float4 previewColor;

        /// <summary>Creates the node for the opcode declared by its <see cref="DsdfOperatorAttribute"/>.</summary>
        protected DsdfGeometryNode()
        {
            DsdfOperatorAttribute? attribute = GetType().GetCustomAttribute<DsdfOperatorAttribute>() ?? throw new InvalidOperationException($"{GetType().FullName} must declare [DsdfOperator].");
            if (!DsdfOperators.TryGet(attribute.Opcode, out DsdfOperatorInfo? info) || info is null)
                throw new InvalidOperationException($"{GetType().FullName} declares unknown opcode 0x{attribute.Opcode:X4}.");

            Opcode = attribute.Opcode;
            Operator = info;
            Name = info.Title;
            previewColor = PreviewPalette(info);

            foreach (DsdfParamGroupInfo group in info.ParameterGroups)
            {
                NodeDataType dataType = group.Kind switch
                {
                    DsdfParamKind.Vector3 => NodeDataType.Vector3,
                    DsdfParamKind.Vector4 => NodeDataType.Vector4,
                    _ => NodeDataType.Float,
                };
                object defaultValue = group.Kind switch
                {
                    DsdfParamKind.Vector3 => new float3((float)group.Defaults[0], (float)group.Defaults[1],
                        (float)group.Defaults[2]),
                    DsdfParamKind.Vector4 => new float4((float)group.Defaults[0], (float)group.Defaults[1],
                        (float)group.Defaults[2], (float)group.Defaults[3]),
                    _ => (float)group.Defaults[0],
                };
                NodePort port = AddInput(group.Name, dataType, defaultValue,
                    allowMultipleConnections: false,
                    min: group.Minimum, max: group.Maximum,
                    step: group.Step > 0 ? group.Step : 0,
                    tooltip: group.Tooltip);
                parameterPorts.Add(port);
            }

            if (info.IsVariableInput)
            {
                shapeInputPorts.Add(AddInput(info.InputNames[0], NodeDataType.Sdf, null,
                    allowMultipleConnections: true,
                    tooltip: "Shapes combined by this node."));
            }
            else
            {
                foreach (string inputName in info.InputNames)
                    shapeInputPorts.Add(AddInput(inputName, NodeDataType.Sdf, null,
                        tooltip: "Child signed distance field."));
            }

            AddOutput("SDF", NodeDataType.Sdf, "Resulting signed distance field.");
        }

        /// <inheritdoc />
        public uint Opcode { get; }

        /// <inheritdoc />
        public virtual uint ExportOpcode => Opcode;

        /// <inheritdoc />
        public DsdfOperatorInfo Operator { get; }

        /// <inheritdoc />
        public IReadOnlyList<NodePort> ParameterPorts => parameterPorts;

        /// <inheritdoc />
        public IReadOnlyList<NodePort> ShapeInputPorts => shapeInputPorts;

        /// <summary>Colour used by previews for this operator.</summary>
        public float4 PreviewColor => previewColor;

        /// <inheritdoc />
        public override object? Evaluate(NodeEvaluationContext context, NodePort? output)
        {
            float[] parameters = new float[Operator.ParameterCount];
            for (int i = 0; i < Operator.ParameterGroups.Length; i++)
            {
                DsdfParamGroupInfo group = Operator.ParameterGroups[i];
                NodePort port = parameterPorts[i];
                switch (group.Kind)
                {
                    case DsdfParamKind.Vector3:
                    {
                        float3 value = context.GetInput(port.Name) as float3? ?? (float3)port.DefaultValue!;
                        WriteGroup(parameters, group, value.x, value.y, value.z);
                        break;
                    }
                    case DsdfParamKind.Vector4:
                    {
                        float4 value = context.GetInput(port.Name) as float4? ?? (float4)port.DefaultValue!;
                        WriteGroup(parameters, group, value.x, value.y, value.z, value.w);
                        break;
                    }
                    default:
                    {
                        float value = context.GetInput<float>(port.Name);
                        WriteGroup(parameters, group, value);
                        break;
                    }
                }
            }

            return EvaluateShape(ExportOpcode, parameters, context);
        }

        /// <summary>
        /// Builds the evaluated shape closure for an opcode with explicit positional
        /// parameters. Used by the base node and by merged nodes that select between
        /// equivalent DSDF operators.
        /// </summary>
        /// <param name="opcode">Opcode to evaluate.</param>
        /// <param name="parameters">Positional operator parameters.</param>
        /// <param name="context">Evaluation context.</param>
        /// <returns>The evaluated shape.</returns>
        protected object? EvaluateShape(uint opcode, float[] parameters, NodeEvaluationContext context)
        {
            List<SdfShape> children = [];
            foreach (NodePort port in shapeInputPorts)
            {
                if (port.AllowMultipleConnections)
                {
                    foreach (object? value in context.GetInputs(port.Name))
                        if (value is SdfShape shape) children.Add(shape);
                }
                else if (context.GetInput(port.Name) is SdfShape shape)
                {
                    children.Add(shape);
                }
            }

            while (children.Count < Operator.MinInputs) children.Add(EmptyShape);

            float[] capturedParameters = parameters;
            SdfShape[] capturedChildren = [.. children];
            float4 color = previewColor;
            string description = DescribeParameters(parameters);
            return new SdfShape(point => DsdfShapeOps.Evaluate(opcode, point, capturedParameters,
                capturedChildren, color), color, description);
        }

        /// <inheritdoc />
        public float[] CollectParameters(Func<NodePort, object?> resolveConnected)
        {
            float[] parameters = new float[Operator.ParameterCount];
            for (int i = 0; i < Operator.ParameterGroups.Length; i++)
            {
                DsdfParamGroupInfo group = Operator.ParameterGroups[i];
                NodePort port = parameterPorts[i];
                bool connected = GraphIsConnected(port);
                object? value = connected ? resolveConnected(port) : port.DefaultValue;
                switch (group.Kind)
                {
                    case DsdfParamKind.Vector3:
                    {
                        float3 vector = value as float3? ?? DefaultVector3(group);
                        WriteGroup(parameters, group, vector.x, vector.y, vector.z);
                        break;
                    }
                    case DsdfParamKind.Vector4:
                    {
                        float4 vector = value as float4? ?? DefaultVector4(group);
                        WriteGroup(parameters, group, vector.x, vector.y, vector.z, vector.w);
                        break;
                    }
                    default:
                    {
                        float scalar = ConvertToFloat(value, (float)group.Defaults[0]);
                        WriteGroup(parameters, group, scalar);
                        break;
                    }
                }
            }
            return parameters;
        }

        /// <inheritdoc />
        public void ApplyParameters(ReadOnlySpan<float> parameters)
        {
            for (int i = 0; i < Operator.ParameterGroups.Length; i++)
            {
                DsdfParamGroupInfo group = Operator.ParameterGroups[i];
                NodePort port = parameterPorts[i];
                port.DefaultValue = group.Kind switch
                {
                    DsdfParamKind.Vector3 => new float3(
                                                ParameterAt(parameters, group, 0, (float)group.Defaults[0]),
                                                ParameterAt(parameters, group, 1, (float)group.Defaults[1]),
                                                ParameterAt(parameters, group, 2, (float)group.Defaults[2])),
                    DsdfParamKind.Vector4 => new float4(
                                                ParameterAt(parameters, group, 0, (float)group.Defaults[0]),
                                                ParameterAt(parameters, group, 1, (float)group.Defaults[1]),
                                                ParameterAt(parameters, group, 2, (float)group.Defaults[2]),
                                                ParameterAt(parameters, group, 3, (float)group.Defaults[3])),
                    _ => ParameterAt(parameters, group, 0, (float)group.Defaults[0]),
                };
            }
        }

        /// <inheritdoc />
        public NodePort? GetParameterPort(int parameterSlot)
        {
            foreach (DsdfParamGroupInfo group in Operator.ParameterGroups)
            {
                if (group.Kind != DsdfParamKind.Float || group.ParameterIndices.Length != 1) continue;
                if (group.ParameterIndices[0] != parameterSlot) continue;
                return parameterPorts[Array.IndexOf(Operator.ParameterGroups, group)];
            }
            return null;
        }

        /// <inheritdoc />
        public virtual void ApplyMaterial(int materialIndex, DsdfMaterial material)
        {
        }

        /// <summary>An empty field used to pad unconnected shape inputs for live preview.</summary>
        protected static SdfShape EmptyShape { get; } =
            new(_ => 1e6f, new float4(0.5f, 0.5f, 0.5f, 1f), "Empty");

        private bool GraphIsConnected(NodePort port) => Graph?.IsInputConnected(port) == true;

        private static float ParameterAt(ReadOnlySpan<float> parameters, DsdfParamGroupInfo group,
            int groupOffset, float fallback)
        {
            int slot = group.ParameterIndices[groupOffset];
            return slot < parameters.Length ? parameters[slot] : fallback;
        }

        private static void WriteGroup(float[] parameters, DsdfParamGroupInfo group, params float[] values)
        {
            for (int i = 0; i < group.ParameterIndices.Length && i < values.Length; i++)
            {
                int slot = group.ParameterIndices[i];
                if (slot < parameters.Length) parameters[slot] = values[i];
            }
        }

        private static float ConvertToFloat(object? value, float fallback)
        {
            if (value is null) return fallback;
            try
            {
                return Convert.ToSingle(value, CultureInfo.InvariantCulture);
            }
            catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
            {
                return fallback;
            }
        }

        private static float3 DefaultVector3(DsdfParamGroupInfo group) => new(
            (float)group.Defaults[0], (float)group.Defaults[1], (float)group.Defaults[2]);

        private static float4 DefaultVector4(DsdfParamGroupInfo group) => new(
            (float)group.Defaults[0], (float)group.Defaults[1],
            (float)group.Defaults[2], (float)group.Defaults[3]);

        private string DescribeParameters(float[] parameters)
        {
            if (parameters.Length == 0) return Operator.Title;
            string values = string.Join(", ", parameters.Select(v =>
                v.ToString("0.###", CultureInfo.InvariantCulture)));
            return $"{Operator.Title} ({values})";
        }

        private static float4 PreviewPalette(DsdfOperatorInfo info)
        {
            uint slot = info.Opcode;
            float hue = (slot * 47u) % 360u / 360f;
            return HsvToRgb(hue, 0.42f, 0.86f);
        }

        private static float4 HsvToRgb(float h, float s, float v)
        {
            float i = MathF.Floor(h * 6f);
            float f = h * 6f - i;
            float p = v * (1f - s);
            float q = v * (1f - f * s);
            float t = v * (1f - (1f - f) * s);
            return ((int)i % 6) switch
            {
                0 => new float4(v, t, p, 1f),
                1 => new float4(q, v, p, 1f),
                2 => new float4(p, v, t, 1f),
                3 => new float4(p, q, v, 1f),
                4 => new float4(t, p, v, 1f),
                _ => new float4(v, p, q, 1f),
            };
        }
    }
}
