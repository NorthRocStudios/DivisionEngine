//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
namespace DivisionEngine.Nodes.Math
{
    /// <summary>
    /// Base class for the polymorphic numeric math nodes. Inputs accept a float or a
    /// float2/float3/float4, broadcasting scalars across vector components. The output
    /// type follows the widest connected input and defaults to float.
    /// </summary>
    public abstract class NumericMathNode : Node
    {
        /// <summary>Creates a numeric math node with the supplied input ports.</summary>
        /// <param name="inputs">Input port names and default scalar values.</param>
        protected NumericMathNode(params (string Name, float DefaultValue)[] inputs)
        {
            foreach ((string name, float defaultValue) in inputs)
            {
                AddInput(name, NodeDataType.Numeric, defaultValue,
                    min: -1_000_000, max: 1_000_000, step: 0.01,
                    tooltip: "Number or vector. Scalar values broadcast across vector components.");
            }
            AddOutput("Result", NodeDataType.Numeric,
                "Result type follows the widest connected input (float when unconnected).");
        }

        /// <inheritdoc />
        public override NodeDataType ResolveOutputDataType(NodePort output)
            => output.Direction == NodePortDirection.Output
                ? NumericMath.TypeForWidth(NumericMath.ResolveInputWidth(this))
                : base.ResolveOutputDataType(output);

        /// <summary>Evaluates a component-wise unary operation.</summary>
        protected static object? EvaluateUnary(NodeEvaluationContext context, string inputName,
            Func<float, float> operation)
            => NumericMath.ApplyUnary(context.GetInput(inputName), operation);

        /// <summary>Evaluates a component-wise binary operation.</summary>
        protected static object? EvaluateBinary(NodeEvaluationContext context, string aName,
            string bName, Func<float, float, float> operation)
            => NumericMath.ApplyBinary(context.GetInput(aName), context.GetInput(bName), operation);

        /// <summary>Evaluates a component-wise ternary operation.</summary>
        protected static object? EvaluateTernary(NodeEvaluationContext context, string aName,
            string bName, string cName, Func<float, float, float, float> operation)
            => NumericMath.ApplyTernary(context.GetInput(aName), context.GetInput(bName),
                context.GetInput(cName), operation);
    }

    /// <summary>Shared component-wise numeric math helpers.</summary>
    internal static class NumericMath
    {
        public static NodeDataType TypeForWidth(int width) => width switch
        {
            2 => NodeDataType.Vector2,
            3 => NodeDataType.Vector3,
            4 => NodeDataType.Vector4,
            _ => NodeDataType.Float,
        };

        public static int ResolveInputWidth(Node node)
        {
            int width = 1;
            foreach (NodePort input in node.Inputs)
            {
                NodeConnection? connection = node.Graph?.GetInputConnection(input);
                if (connection is null) continue;
                NodeDataType type = connection.Output.Node.ResolveOutputDataType(connection.Output);
                width = System.Math.Max(width, WidthOfKind(type.Kind));
            }
            return width;
        }

        public static object? ApplyUnary(object? value, Func<float, float> operation)
        {
            int width = System.Math.Max(1, WidthOf(value));
            float[] components = Expand(value, width);
            for (int i = 0; i < width; i++) components[i] = operation(components[i]);
            return Combine(width, components);
        }

        public static object? ApplyBinary(object? a, object? b, Func<float, float, float> operation)
        {
            int width = System.Math.Max(System.Math.Max(1, WidthOf(a)), WidthOf(b));
            float[] av = Expand(a, width);
            float[] bv = Expand(b, width);
            for (int i = 0; i < width; i++) av[i] = operation(av[i], bv[i]);
            return Combine(width, av);
        }

        public static object? ApplyTernary(object? a, object? b, object? c,
            Func<float, float, float, float> operation)
        {
            int width = System.Math.Max(System.Math.Max(1, WidthOf(a)),
                System.Math.Max(WidthOf(b), WidthOf(c)));
            float[] av = Expand(a, width);
            float[] bv = Expand(b, width);
            float[] cv = Expand(c, width);
            for (int i = 0; i < width; i++) av[i] = operation(av[i], bv[i], cv[i]);
            return Combine(width, av);
        }

        /// <summary>Computes the dot product of two numeric values.</summary>
        /// <remarks>
        /// Scalars broadcast to the width of the wider input, and shorter vectors are
        /// padded with zeroes, so a float2 dotted with a float3 is a 3D dot product
        /// with z = 0.
        /// </remarks>
        public static float Dot(object? a, object? b)
        {
            int width = System.Math.Max(1, System.Math.Max(WidthOf(a), WidthOf(b)));
            float[] av = Expand(a, width);
            float[] bv = Expand(b, width);
            float sum = 0f;
            for (int i = 0; i < width; i++) sum += av[i] * bv[i];
            return sum;
        }

        /// <summary>Computes the 3D cross product A × B.</summary>
        /// <remarks>
        /// Scalars broadcast to (x, x, x), float2 inputs use z = 0, and the w
        /// component of a float4 is ignored.
        /// </remarks>
        public static float3 Cross(object? a, object? b)
        {
            float[] av = Expand(a, 3);
            float[] bv = Expand(b, 3);
            return new float3(
                av[1] * bv[2] - av[2] * bv[1],
                av[2] * bv[0] - av[0] * bv[2],
                av[0] * bv[1] - av[1] * bv[0]);
        }

        private static int WidthOfKind(NodeValueKind kind) => kind switch
        {
            NodeValueKind.Vector2 => 2,
            NodeValueKind.Vector3 => 3,
            NodeValueKind.Vector4 or NodeValueKind.Color => 4,
            _ => 1,
        };

        private static int WidthOf(object? value) => value switch
        {
            float2 => 2,
            float3 => 3,
            float4 => 4,
            _ => 1,
        };

        private static float[] Expand(object? value, int width)
        {
            float[] components = new float[width];
            switch (value)
            {
                case float f:
                    Array.Fill(components, f);
                    break;
                case int i:
                    Array.Fill(components, i);
                    break;
                case float2 v:
                    components[0] = v.x;
                    if (width > 1) components[1] = v.y;
                    break;
                case float3 v:
                    components[0] = v.x;
                    if (width > 1) components[1] = v.y;
                    if (width > 2) components[2] = v.z;
                    break;
                case float4 v:
                    components[0] = v.x;
                    if (width > 1) components[1] = v.y;
                    if (width > 2) components[2] = v.z;
                    if (width > 3) components[3] = v.w;
                    break;
            }
            return components;
        }

        private static object Combine(int width, float[] components) => width switch
        {
            2 => new float2(components[0], components[1]),
            3 => new float3(components[0], components[1], components[2]),
            4 => new float4(components[0], components[1], components[2], components[3]),
            _ => components[0],
        };
    }

    /// <summary>Adds two numbers or vectors component-wise.</summary>
    [NodeMenuItem("Math/Add", Description = "Adds two numbers or vectors component-wise.",
        Icon = "Plus")]
    public sealed class AddNode : NumericMathNode
    {
        /// <summary>Creates an Add node.</summary>
        public AddNode() : base(("A", 0f), ("B", 0f)) { }

        /// <inheritdoc />
        public override object? Evaluate(NodeEvaluationContext context, NodePort? output)
            => EvaluateBinary(context, "A", "B", static (a, b) => a + b);
    }

    /// <summary>Subtracts two numbers or vectors component-wise.</summary>
    [NodeMenuItem("Math/Subtract", Description = "Subtracts B from A for numbers or vectors.",
        Icon = "Minus")]
    public sealed class SubtractNode : NumericMathNode
    {
        /// <summary>Creates a Subtract node.</summary>
        public SubtractNode() : base(("A", 0f), ("B", 0f)) { }

        /// <inheritdoc />
        public override object? Evaluate(NodeEvaluationContext context, NodePort? output)
            => EvaluateBinary(context, "A", "B", static (a, b) => a - b);
    }

    /// <summary>Multiplies two numbers or vectors component-wise.</summary>
    [NodeMenuItem("Math/Multiply", Description = "Multiplies two numbers or vectors component-wise.",
        Icon = "Asterisk")]
    public sealed class MultiplyNode : NumericMathNode
    {
        /// <summary>Creates a Multiply node.</summary>
        public MultiplyNode() : base(("A", 1f), ("B", 1f)) { }

        /// <inheritdoc />
        public override object? Evaluate(NodeEvaluationContext context, NodePort? output)
            => EvaluateBinary(context, "A", "B", static (a, b) => a * b);
    }

    /// <summary>Divides two numbers or vectors component-wise.</summary>
    [NodeMenuItem("Math/Divide", Description = "Divides A by B component-wise. Division by zero yields 0.",
        Icon = "Division")]
    public sealed class DivideNode : NumericMathNode
    {
        /// <summary>Creates a Divide node.</summary>
        public DivideNode() : base(("A", 1f), ("B", 1f)) { }

        /// <inheritdoc />
        public override object? Evaluate(NodeEvaluationContext context, NodePort? output)
            => EvaluateBinary(context, "A", "B", static (a, b) =>
                MathF.Abs(b) < 1e-8f ? 0f : a / b);
    }

    /// <summary>Computes a component-wise floating-point remainder.</summary>
    [NodeMenuItem("Math/Modulo", Description = "Returns the component-wise remainder of A divided by B.",
        Icon = "Percent")]
    public sealed class ModuloNode : NumericMathNode
    {
        /// <summary>Creates a Modulo node.</summary>
        public ModuloNode() : base(("A", 1f), ("B", 1f)) { }

        /// <inheritdoc />
        public override object? Evaluate(NodeEvaluationContext context, NodePort? output)
            => EvaluateBinary(context, "A", "B", static (a, b) =>
                MathF.Abs(b) < 1e-8f ? 0f : a % b);
    }

    /// <summary>Rounds a number or vector to the nearest integer per component.</summary>
    [NodeMenuItem("Math/Round", Description = "Rounds a number or vector to the nearest integer.",
        Icon = "Numeric")]
    public sealed class RoundNode : NumericMathNode
    {
        /// <summary>Creates a Round node.</summary>
        public RoundNode() : base(("Value", 0f)) { }

        /// <inheritdoc />
        public override object? Evaluate(NodeEvaluationContext context, NodePort? output)
            => EvaluateUnary(context, "Value", static value => MathF.Round(value));
    }

    /// <summary>Linearly interpolates between two numbers or vectors.</summary>
    [NodeMenuItem("Math/Lerp", Description = "Linearly interpolates from A to B by T.",
        Icon = "Gradient")]
    public sealed class LerpNode : NumericMathNode
    {
        /// <summary>Creates a Lerp node.</summary>
        public LerpNode() : base(("A", 0f), ("B", 1f), ("T", 0.5f)) { }

        /// <inheritdoc />
        public override object? Evaluate(NodeEvaluationContext context, NodePort? output)
            => EvaluateTernary(context, "A", "B", "T", static (a, b, t) => a + (b - a) * t);
    }

    /// <summary>Inverse linear interpolation: returns the parameter between A and B.</summary>
    [NodeMenuItem("Math/Inverse Lerp", Description = "Returns the normalized parameter between A and B.",
        Icon = "GradientHorizontal")]
    public sealed class InverseLerpNode : NumericMathNode
    {
        /// <summary>Creates an Inverse Lerp node.</summary>
        public InverseLerpNode() : base(("A", 0f), ("B", 1f), ("Value", 0.5f)) { }

        /// <inheritdoc />
        public override object? Evaluate(NodeEvaluationContext context, NodePort? output)
            => EvaluateTernary(context, "A", "B", "Value", static (a, b, value) =>
            {
                float denominator = b - a;
                return MathF.Abs(denominator) < 1e-8f ? 0f : (value - a) / denominator;
            });
    }

    /// <summary>Legacy merged math node kept loadable for older graphs.</summary>
    [NodeCatalogHidden]
    [NodeMenuItem("Math/Math", Description = "Legacy merged math node.", Icon = "Calculator")]
    public sealed class MathNode : Node
    {
        /// <summary>Creates a legacy merged math node.</summary>
        public MathNode()
        {
            Name = "Math";
            AddInput("A", 0f, min: -1_000_000, max: 1_000_000, step: 0.01);
            AddInput("B", 0f, min: -1_000_000, max: 1_000_000, step: 0.01);
            AddOutput<float>("Result");
        }

        /// <summary>Arithmetic operation performed by the legacy node.</summary>
        [NodeProperty(DisplayName = "Operation")]
        public ArithmeticOperation Operation { get; set; } = ArithmeticOperation.Add;

        /// <inheritdoc />
        public override object? Evaluate(NodeEvaluationContext context, NodePort? output)
        {
            float a = context.GetInput<float>("A");
            float b = context.GetInput<float>("B");
            return Operation switch
            {
                ArithmeticOperation.Subtract => a - b,
                ArithmeticOperation.Multiply => a * b,
                _ => a + b,
            };
        }
    }

    /// <summary>Operations supported by the legacy <see cref="MathNode"/>.</summary>
    public enum ArithmeticOperation
    {
        /// <summary>A + B.</summary>
        Add,
        /// <summary>A - B.</summary>
        Subtract,
        /// <summary>A * B.</summary>
        Multiply,
    }
}
