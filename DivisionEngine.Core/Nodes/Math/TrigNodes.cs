//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
namespace DivisionEngine.Nodes.Math
{
    /// <summary>Sine of a number or vector, in radians.</summary>
    [NodeMenuItem("Math/Trig/Sin", Description = "Computes the sine of a number or vector (radians).",
        Icon = "Function")]
    public sealed class SinNode : NumericMathNode
    {
        /// <summary>Creates a Sin node.</summary>
        public SinNode() : base(("Value", 0f)) { }

        /// <inheritdoc />
        public override object? Evaluate(NodeEvaluationContext context, NodePort? output)
            => EvaluateUnary(context, "Value", static value => MathF.Sin(value));
    }

    /// <summary>Cosine of a number or vector, in radians.</summary>
    [NodeMenuItem("Math/Trig/Cos", Description = "Computes the cosine of a number or vector (radians).",
        Icon = "Function")]
    public sealed class CosNode : NumericMathNode
    {
        /// <summary>Creates a Cos node.</summary>
        public CosNode() : base(("Value", 0f)) { }

        /// <inheritdoc />
        public override object? Evaluate(NodeEvaluationContext context, NodePort? output)
            => EvaluateUnary(context, "Value", static value => MathF.Cos(value));
    }

    /// <summary>Tangent of a number or vector, in radians.</summary>
    [NodeMenuItem("Math/Trig/Tangent", Description = "Computes the tangent of a number or vector (radians).",
        Icon = "Function")]
    public sealed class TangentNode : NumericMathNode
    {
        /// <summary>Creates a Tangent node.</summary>
        public TangentNode() : base(("Value", 0f)) { }

        /// <inheritdoc />
        public override object? Evaluate(NodeEvaluationContext context, NodePort? output)
            => EvaluateUnary(context, "Value", static value => MathF.Tan(value));
    }

    /// <summary>Inverse sine of a number or vector, in radians.</summary>
    [NodeMenuItem("Math/Trig/Asin", Description = "Computes the inverse sine of a number or vector (radians).",
        Icon = "Function")]
    public sealed class AsinNode : NumericMathNode
    {
        /// <summary>Creates an Asin node.</summary>
        public AsinNode() : base(("Value", 0f)) { }

        /// <inheritdoc />
        public override object? Evaluate(NodeEvaluationContext context, NodePort? output)
            => EvaluateUnary(context, "Value", static value => MathF.Asin(System.Math.Clamp(value, -1f, 1f)));
    }

    /// <summary>Inverse cosine of a number or vector, in radians.</summary>
    [NodeMenuItem("Math/Trig/Acos", Description = "Computes the inverse cosine of a number or vector (radians).",
        Icon = "Function")]
    public sealed class AcosNode : NumericMathNode
    {
        /// <summary>Creates an Acos node.</summary>
        public AcosNode() : base(("Value", 0f)) { }

        /// <inheritdoc />
        public override object? Evaluate(NodeEvaluationContext context, NodePort? output)
            => EvaluateUnary(context, "Value", static value => MathF.Acos(System.Math.Clamp(value, -1f, 1f)));
    }

    /// <summary>Inverse tangent of a number or vector, in radians.</summary>
    [NodeMenuItem("Math/Trig/Atan", Description = "Computes the inverse tangent of a number or vector (radians).",
        Icon = "Function")]
    public sealed class AtanNode : NumericMathNode
    {
        /// <summary>Creates an Atan node.</summary>
        public AtanNode() : base(("Value", 0f)) { }

        /// <inheritdoc />
        public override object? Evaluate(NodeEvaluationContext context, NodePort? output)
            => EvaluateUnary(context, "Value", static value => MathF.Atan(value));
    }
}
