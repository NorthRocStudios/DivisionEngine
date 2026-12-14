//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Components.FieldAttributes;
using DivisionEngine.Dsdf;
using DivisionEngine.Nodes.Sdf;
using System.Globalization;

namespace DivisionEngine.Nodes.Geometry
{
    // ---------------------------------------------------------------------
    // Primitives
    // ---------------------------------------------------------------------

    /// <summary>Sphere primitive node.</summary>
    [DsdfOperator(DsdfOpcode.Sphere)]
    public sealed class DsdfSphereNode : DsdfGeometryNode { }

    /// <summary>Box primitive node.</summary>
    [NodeCatalogHidden]
    [DsdfOperator(DsdfOpcode.Box)]
    public sealed class DsdfBoxNode : DsdfGeometryNode { }

    /// <summary>
    /// Box primitive node with an optional corner radius. A radius of zero is an exact
    /// box, so this is the catalog's single box authoring node.
    /// </summary>
    [DsdfOperator(DsdfOpcode.RoundedBox)]
    [NodeMenuItem("Geometry/Primitives/Box",
        Description = "An axis-aligned box with optional rounded corners.",
        Icon = "CubeOutline")]
    public sealed class DsdfRoundedBoxNode : DsdfGeometryNode
    {
        /// <summary>Creates a box node with zero rounding.</summary>
        public DsdfRoundedBoxNode()
        {
            Name = "Box";
            FindPort("Rounding", NodePortDirection.Input)?.DefaultValue = 0f;
        }
    }

    /// <summary>Torus primitive node.</summary>
    [DsdfOperator(DsdfOpcode.Torus)]
    public sealed class DsdfTorusNode : DsdfGeometryNode { }

    /// <summary>Cylinder primitive node.</summary>
    [DsdfOperator(DsdfOpcode.Cylinder)]
    public sealed class DsdfCylinderNode : DsdfGeometryNode { }

    /// <summary>Capsule primitive node.</summary>
    [DsdfOperator(DsdfOpcode.Capsule)]
    public sealed class DsdfCapsuleNode : DsdfGeometryNode { }

    /// <summary>Cone primitive node.</summary>
    [DsdfOperator(DsdfOpcode.Cone)]
    public sealed class DsdfConeNode : DsdfGeometryNode { }

    /// <summary>Plane primitive node.</summary>
    [DsdfOperator(DsdfOpcode.Plane)]
    public sealed class DsdfPlaneNode : DsdfGeometryNode { }

    /// <summary>Ellipsoid primitive node.</summary>
    [DsdfOperator(DsdfOpcode.Ellipsoid)]
    public sealed class DsdfEllipsoidNode : DsdfGeometryNode { }

    /// <summary>Pyramid primitive node.</summary>
    [DsdfOperator(DsdfOpcode.Pyramid)]
    public sealed class DsdfPyramidNode : DsdfGeometryNode { }

    /// <summary>Hexagonal prism primitive node.</summary>
    [DsdfOperator(DsdfOpcode.HexPrism)]
    public sealed class DsdfHexPrismNode : DsdfGeometryNode { }

    /// <summary>Link primitive node.</summary>
    [DsdfOperator(DsdfOpcode.Link)]
    public sealed class DsdfLinkNode : DsdfGeometryNode { }

    // ---------------------------------------------------------------------
    // Transforms
    // ---------------------------------------------------------------------

    /// <summary>Translation wrapper node.</summary>
    [DsdfOperator(DsdfOpcode.Translate)]
    public sealed class DsdfTranslateNode : DsdfGeometryNode { }

    /// <summary>Rotation wrapper node.</summary>
    [DsdfOperator(DsdfOpcode.Rotate)]
    public sealed class DsdfRotateNode : DsdfGeometryNode { }

    /// <summary>Scale wrapper node.</summary>
    [DsdfOperator(DsdfOpcode.Scale)]
    public sealed class DsdfScaleNode : DsdfGeometryNode { }

    /// <summary>Mirror wrapper node.</summary>
    [DsdfOperator(DsdfOpcode.Mirror)]
    public sealed class DsdfMirrorNode : DsdfGeometryNode { }

    // ---------------------------------------------------------------------
    // Combines
    // ---------------------------------------------------------------------

    /// <summary>
    /// Combined boolean node. Union, subtraction and intersection share the same two
    /// shape inputs and no numeric parameters, so the editor presents them as one node
    /// with an Operation property instead of three near-identical node types.
    /// </summary>
    [DsdfOperator(DsdfOpcode.Union)]
    [NodeMenuItem("Geometry/Combine/Boolean",
        Description = "Combines two shapes with union, subtraction or intersection.",
        Icon = "Merge")]
    public sealed class DsdfUnionNode : DsdfGeometryNode
    {
        /// <summary>Creates a combined boolean node.</summary>
        public DsdfUnionNode()
        {
            Name = "Boolean";
        }

        /// <summary>Boolean operation performed by the node.</summary>
        [NodeProperty(DisplayName = "Operation")]
        public BooleanOperation Operation { get; set; } = BooleanOperation.Union;

        /// <inheritdoc />
        public override uint ExportOpcode => Operation switch
        {
            BooleanOperation.Subtract => DsdfOpcode.Subtract,
            BooleanOperation.Intersect => DsdfOpcode.Intersect,
            _ => DsdfOpcode.Union,
        };

        /// <inheritdoc />
        public override object? Evaluate(NodeEvaluationContext context, NodePort? output) =>
            EvaluateShape(ExportOpcode, [], context);
    }

    /// <summary>Boolean operations exposed by <see cref="DsdfUnionNode"/>.</summary>
    public enum BooleanOperation
    {
        /// <summary>Combines both shapes.</summary>
        Union,
        /// <summary>Subtracts the second shape from the first.</summary>
        Subtract,
        /// <summary>Keeps only the overlap.</summary>
        Intersect,
    }

    /// <summary>Smooth union node.</summary>
    [DsdfOperator(DsdfOpcode.SmoothUnion)]
    public sealed class DsdfSmoothUnionNode : DsdfGeometryNode { }

    /// <summary>Subtraction node. Superseded in the add menu by the combined Boolean node.</summary>
    [NodeCatalogHidden]
    [DsdfOperator(DsdfOpcode.Subtract)]
    public sealed class DsdfSubtractNode : DsdfGeometryNode { }

    /// <summary>Smooth subtraction node.</summary>
    [DsdfOperator(DsdfOpcode.SmoothSubtract)]
    public sealed class DsdfSmoothSubtractNode : DsdfGeometryNode { }

    /// <summary>Intersection node. Superseded in the add menu by the combined Boolean node.</summary>
    [NodeCatalogHidden]
    [DsdfOperator(DsdfOpcode.Intersect)]
    public sealed class DsdfIntersectNode : DsdfGeometryNode { }

    /// <summary>Smooth intersection node.</summary>
    [DsdfOperator(DsdfOpcode.SmoothIntersect)]
    public sealed class DsdfSmoothIntersectNode : DsdfGeometryNode { }

    /// <summary>Variable-arity hard union node.</summary>
    [DsdfOperator(DsdfOpcode.UnionList)]
    public sealed class DsdfUnionListNode : DsdfGeometryNode { }

    /// <summary>Variable-arity smooth union node.</summary>
    [DsdfOperator(DsdfOpcode.SmoothUnionList)]
    public sealed class DsdfSmoothUnionListNode : DsdfGeometryNode { }

    // ---------------------------------------------------------------------
    // Modifiers
    // ---------------------------------------------------------------------

    /// <summary>Round/offset modifier node.</summary>
    [DsdfOperator(DsdfOpcode.Round)]
    public sealed class DsdfRoundNode : DsdfGeometryNode { }

    /// <summary>Shell modifier node.</summary>
    [DsdfOperator(DsdfOpcode.Shell)]
    public sealed class DsdfShellNode : DsdfGeometryNode { }

    /// <summary>Onion modifier node: repeats the child's shell in layers.</summary>
    [DsdfOperator(DsdfOpcode.Onion)]
    public sealed class DsdfOnionNode : DsdfGeometryNode { }

    /// <summary>Slice modifier node: cuts the child with an arbitrary plane.</summary>
    [DsdfOperator(DsdfOpcode.Slice)]
    public sealed class DsdfSliceNode : DsdfGeometryNode { }

    /// <summary>Value-noise displacement modifier node.</summary>
    [DsdfOperator(DsdfOpcode.DisplaceNoise)]
    public sealed class DsdfDisplaceNoiseNode : DsdfGeometryNode { }

    /// <summary>Twist modifier node.</summary>
    [DsdfOperator(DsdfOpcode.Twist)]
    public sealed class DsdfTwistNode : DsdfGeometryNode { }

    /// <summary>Elongate modifier node.</summary>
    [DsdfOperator(DsdfOpcode.Elongate)]
    public sealed class DsdfElongateNode : DsdfGeometryNode { }

    // ---------------------------------------------------------------------
    // Repetition
    // ---------------------------------------------------------------------

    /// <summary>Cartesian domain repetition node.</summary>
    [DsdfOperator(DsdfOpcode.RepeatCartesian)]
    public sealed class DsdfRepeatCartesianNode : DsdfGeometryNode { }

    /// <summary>Radial domain repetition node.</summary>
    [DsdfOperator(DsdfOpcode.RepeatRadial)]
    public sealed class DsdfRepeatRadialNode : DsdfGeometryNode { }

    // ---------------------------------------------------------------------
    // Fractals
    // ---------------------------------------------------------------------

    /// <summary>Mandelbulb fractal node.</summary>
    [DsdfOperator(DsdfOpcode.Mandelbulb)]
    public sealed class DsdfMandelbulbNode : DsdfGeometryNode { }

    /// <summary>Menger sponge fractal node.</summary>
    [DsdfOperator(DsdfOpcode.MengerSponge)]
    public sealed class DsdfMengerSpongeNode : DsdfGeometryNode { }

    /// <summary>Mandelbox fractal node.</summary>
    [DsdfOperator(DsdfOpcode.Mandelbox)]
    public sealed class DsdfMandelboxNode : DsdfGeometryNode { }

    // ---------------------------------------------------------------------
    // Material
    // ---------------------------------------------------------------------

    /// <summary>
    /// Binds a material to a child shape. The node carries the material index the file
    /// format stores plus the material's display properties so the geometry editor can
    /// preview and edit colours without a separate material window.
    /// </summary>
    [DsdfOperator(DsdfOpcode.SetMaterial)]
    public sealed class DsdfSetMaterialNode : Node, IDsdfGeometryNode
    {
        private readonly NodePort shapeInput;
        private readonly NodePort[] shapeInputs;

        /// <summary>Creates a material-binding node.</summary>
        public DsdfSetMaterialNode()
        {
            Operator = DsdfOperators.All.First(info => info.Opcode == DsdfOpcode.SetMaterial);
            Name = "Set Material";
            shapeInput = AddInput("SDF", NodeDataType.Sdf, null, tooltip: "Shape to bind the material to.");
            shapeInputs = [shapeInput];
            AddOutput("SDF", NodeDataType.Sdf, "The child shape with the material bound.");
        }

        /// <summary>Material slot this node writes.</summary>
        [NodeProperty(DisplayName = "Material Index", Min = 0, Max = 1024, Step = 1)]
        public int MaterialIndex { get; set; }

        /// <summary>Linear RGBA base colour of the material.</summary>
        [NodeProperty(DisplayName = "Base Color")]
        [Color]
        public float4 BaseColor { get; set; } = new(0.75f, 0.78f, 0.82f, 1f);

        /// <summary>Metallic response of the material.</summary>
        [NodeProperty(Min = 0, Max = 1, Step = 0.01)]
        public float Metallic { get; set; }

        /// <summary>Roughness of the material.</summary>
        [NodeProperty(Min = 0, Max = 1, Step = 0.01)]
        public float Roughness { get; set; } = 1f;

        /// <summary>Linear RGBA emission colour.</summary>
        [NodeProperty(DisplayName = "Emission")]
        [Color]
        public float4 Emission { get; set; }

        /// <summary>Scale on the dielectric F0 derived from the index of refraction.</summary>
        [NodeProperty(Min = 0, Max = 1, Step = 0.01)]
        public float Specular { get; set; } = 1f;

        /// <summary>Index of refraction, driving dielectric F0 and refraction bending.</summary>
        [NodeProperty(Min = 1, Max = 3, Step = 0.01)]
        public float Ior { get; set; } = 1.5f;

        /// <summary>Fraction of light that refracts instead of being shaded as a surface.</summary>
        [NodeProperty(Min = 0, Max = 1, Step = 0.01)]
        public float Transmission { get; set; }

        /// <summary>Beer-Lambert tint of transmitted light.</summary>
        [NodeProperty(DisplayName = "Absorption Color")]
        [Color]
        public float4 AbsorptionColor { get; set; } = new(1f, 1f, 1f, 1f);

        /// <summary>Distance at which the absorption colour is the transmitted colour.</summary>
        [NodeProperty(DisplayName = "Absorption Distance", Min = 0.01, Max = 1000, Step = 0.01)]
        public float AbsorptionDistance { get; set; } = 1f;

        /// <summary>Multiplier on the emission colour.</summary>
        [NodeProperty(DisplayName = "Emission Strength", Min = 0, Max = 100, Step = 0.01)]
        public float EmissionStrength { get; set; } = 1f;

        /// <summary>Scale on normal perturbation from a normal or height texture.</summary>
        [NodeProperty(DisplayName = "Normal Strength", Min = 0, Max = 10, Step = 0.01)]
        public float NormalStrength { get; set; } = 1f;

        /// <summary>Blend between computed ambient occlusion and none.</summary>
        [NodeProperty(Min = 0, Max = 1, Step = 0.01)]
        public float Occlusion { get; set; } = 1f;

        /// <inheritdoc />
        public uint Opcode => DsdfOpcode.SetMaterial;

        /// <inheritdoc />
        public uint ExportOpcode => Opcode;

        /// <inheritdoc />
        public DsdfOperatorInfo Operator { get; }

        /// <inheritdoc />
        public IReadOnlyList<NodePort> ParameterPorts => [];

        /// <inheritdoc />
        public IReadOnlyList<NodePort> ShapeInputPorts => shapeInputs;

        /// <inheritdoc />
        public override object? Evaluate(NodeEvaluationContext context, NodePort? output)
        {
            SdfShape child = context.GetInput(shapeInput.Name) as SdfShape ?? EmptyShape;
            float4 color = BaseColor;
            int material = MaterialIndex;
            return child.WithMaterial(material, color, $"Set Material {material.ToString(CultureInfo.InvariantCulture)}");
        }

        /// <inheritdoc />
        public float[] CollectParameters(Func<NodePort, object?> resolveConnected) =>
            [(float)MaterialIndex];

        /// <inheritdoc />
        public void ApplyParameters(ReadOnlySpan<float> parameters)
        {
            if (parameters.Length > 0) MaterialIndex = (int)parameters[0];
        }

        /// <inheritdoc />
        public NodePort? GetParameterPort(int parameterSlot) => null;

        /// <inheritdoc />
        public void ApplyMaterial(int materialIndex, DsdfMaterial material)
        {
            MaterialIndex = materialIndex;
            BaseColor = material.BaseColor;
            Metallic = material.Metallic;
            Roughness = material.Roughness;
            Emission = material.Emission;
            Specular = material.Specular;
            Ior = material.Ior;
            Transmission = material.Transmission;
            AbsorptionColor = material.AbsorptionColor;
            AbsorptionDistance = material.AbsorptionDistance;
            EmissionStrength = material.EmissionStrength;
            NormalStrength = material.NormalStrength;
            Occlusion = material.Occlusion;
        }

        private static SdfShape EmptyShape { get; } =
            new(_ => 1e6f, new float4(0.5f, 0.5f, 0.5f, 1f), "Empty");
    }

    /// <summary>Terminal node that marks the geometry graph's exported root.</summary>
    [NodeMenuItem("Output/Geometry Output", Description = "The final SDF shape exported as the .dsdf root.", Icon = "Monitor")]
    public sealed class GeometryOutputNode : Node
    {
        /// <summary>Creates a geometry output node.</summary>
        public GeometryOutputNode()
        {
            Name = "Geometry Output";
            AddInput("SDF", NodeDataType.Sdf, null, tooltip: "The shape this graph produces.");
        }

        /// <inheritdoc />
        public override object? Evaluate(NodeEvaluationContext context, NodePort? output)
            => context.GetInput("SDF");
    }

    /// <summary>
    /// Exposes a named parameter the exported document lists in its <c>controls</c>
    /// block. A control node's output can drive one or many float parameter ports, which
    /// mirrors the format's <c>targets</c> list.
    /// </summary>
    [NodeMenuItem("Geometry/Parameters/Control", Description = "A named parameter exported as a DSDF control.", Icon = "Tune")]
    public sealed class GeometryParameterNode : Node
    {
        /// <summary>Creates a control node.</summary>
        public GeometryParameterNode()
        {
            Name = "Control";
            AddOutput<float>("Value", "The control's current value.");
        }

        /// <summary>Value used when a host does not override the control.</summary>
        [NodeProperty(DisplayName = "Default", Step = 0.01)]
        public float DefaultValue { get; set; } = 0.5f;

        /// <summary>Suggested lower bound for editors.</summary>
        [NodeProperty(Min = -1000000, Max = 1000000, Step = 0.01)]
        public float Minimum { get; set; }

        /// <summary>Suggested upper bound for editors.</summary>
        [NodeProperty(Min = -1000000, Max = 1000000, Step = 0.01)]
        public float Maximum { get; set; } = 1f;

        /// <inheritdoc />
        public override object? Evaluate(NodeEvaluationContext context, NodePort? output) => DefaultValue;
    }

    /// <summary>
    /// Maps opcodes to the editor node types that implement them. Used by the DSDF graph
    /// importer and by tests that assert operator coverage.
    /// </summary>
    public static class DsdfNodeCatalog
    {
        private static readonly Lock Gate = new();
        private static Dictionary<uint, Type>? types;
        private static List<uint>? missing;

        /// <summary>Creates the node for an opcode.</summary>
        /// <param name="opcode">Opcode to create.</param>
        /// <param name="node">Created node, or null.</param>
        /// <returns>True when a node type exists for the opcode.</returns>
        public static bool TryCreate(uint opcode, out Node? node)
        {
            node = null;

            // The editor merges the three parameterless boolean operations into one node;
            // imported documents still map to the merged type with the right operation.
            if (opcode is DsdfOpcode.Subtract or DsdfOpcode.Intersect)
            {
                node = new DsdfUnionNode
                {
                    Operation = opcode == DsdfOpcode.Subtract
                        ? BooleanOperation.Subtract
                        : BooleanOperation.Intersect,
                };
                return true;
            }

            if (!TryGetType(opcode, out Type? type) || type is null) return false;
            node = (Node?)Activator.CreateInstance(type);
            return node is not null;
        }

        /// <summary>Finds the node type that implements an opcode.</summary>
        /// <param name="opcode">Opcode to look for.</param>
        /// <param name="type">Node type, or null.</param>
        public static bool TryGetType(uint opcode, out Type? type)
        {
            EnsureBuilt();
            return types!.TryGetValue(opcode, out type);
        }

        /// <summary>All opcodes that have an editor node.</summary>
        public static IReadOnlyCollection<uint> Opcodes
        {
            get
            {
                EnsureBuilt();
                return types!.Keys;
            }
        }

        /// <summary>Operator opcodes missing an editor node. Used by coverage tests.</summary>
        public static IReadOnlyList<uint> MissingOperators
        {
            get
            {
                EnsureBuilt();
                return missing!;
            }
        }

        private static void EnsureBuilt()
        {
            lock (Gate)
            {
                if (types is not null) return;
                Dictionary<uint, Type> found = [];
                foreach (Type type in typeof(DsdfGeometryNode).Assembly.GetTypes())
                {
                    if (type.IsAbstract || !typeof(Node).IsAssignableFrom(type)) continue;
                    DsdfOperatorAttribute? attribute = type
                        .GetCustomAttributes(typeof(DsdfOperatorAttribute), inherit: false)
                        .OfType<DsdfOperatorAttribute>()
                        .FirstOrDefault();
                    if (attribute is null) continue;
                    found.TryAdd(attribute.Opcode, type);
                }
                types = found;
                missing = [.. DsdfOperators.All.Select(info => info.Opcode).Where(op => !found.ContainsKey(op))];
            }
        }
    }
}
