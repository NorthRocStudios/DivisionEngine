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
    /// Combined arithmetic node. Add, subtract and multiply all take two float inputs and
    /// return one float, so the editor exposes them as one node with an Operation
    /// property instead of three near-identical catalog entries.
    /// </summary>
    [NodeMenuItem("Math/Math", Description = "Adds, subtracts or multiplies two float values.",
        Icon = "Calculator")]
    public sealed class MathNode : Node
    {
        /// <summary>Creates a combined math node.</summary>
        public MathNode()
        {
            Name = "Math";
            AddInput("A", 0f, min: -1000000, max: 1000000, step: 0.01);
            AddInput("B", 0f, min: -1000000, max: 1000000, step: 0.01);
            AddOutput<float>("Result");
        }

        /// <summary>Arithmetic operation performed by the node.</summary>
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

    /// <summary>Operations exposed by <see cref="MathNode"/>.</summary>
    public enum ArithmeticOperation
    {
        /// <summary>A + B.</summary>
        Add,
        /// <summary>A - B.</summary>
        Subtract,
        /// <summary>A * B.</summary>
        Multiply,
    }

    /// <summary>
    /// Adds two float values. Superseded in the add menu by <see cref="MathNode"/>; kept
    /// registered so existing node graphs continue to load.
    /// </summary>
    [NodeCatalogHidden]
    [NodeMenuItem("Math/Add", Description = "Adds two float values.", Icon = "Plus")]
    public sealed class AddNode : Node
    {
        /// <summary>Creates an add node.</summary>
        public AddNode()
        {
            Name = "Add";
            AddInput("A", 0f, min: -1000000, max: 1000000, step: 0.01);
            AddInput("B", 0f, min: -1000000, max: 1000000, step: 0.01);
            AddOutput<float>("Result");
        }

        /// <inheritdoc />
        public override object? Evaluate(NodeEvaluationContext context, NodePort? output)
            => context.GetInput<float>("A") + context.GetInput<float>("B");
    }

    /// <summary>
    /// Multiplies two float values. Superseded in the add menu by <see cref="MathNode"/>.
    /// </summary>
    [NodeCatalogHidden]
    [NodeMenuItem("Math/Multiply", Description = "Multiplies two float values.", Icon = "Asterisk")]
    public sealed class MultiplyNode : Node
    {
        /// <summary>Creates a multiply node.</summary>
        public MultiplyNode()
        {
            Name = "Multiply";
            AddInput("A", 1f, min: -1000000, max: 1000000, step: 0.01);
            AddInput("B", 1f, min: -1000000, max: 1000000, step: 0.01);
            AddOutput<float>("Result");
        }

        /// <inheritdoc />
        public override object? Evaluate(NodeEvaluationContext context, NodePort? output)
            => context.GetInput<float>("A") * context.GetInput<float>("B");
    }

    /// <summary>
    /// Subtracts one float from another. Superseded in the add menu by <see cref="MathNode"/>.
    /// </summary>
    [NodeCatalogHidden]
    [NodeMenuItem("Math/Subtract", Description = "Subtracts B from A.", Icon = "Minus")]
    public sealed class SubtractNode : Node
    {
        /// <summary>Creates a subtract node.</summary>
        public SubtractNode()
        {
            Name = "Subtract";
            AddInput("A", 0f, min: -1000000, max: 1000000, step: 0.01);
            AddInput("B", 0f, min: -1000000, max: 1000000, step: 0.01);
            AddOutput<float>("Result");
        }

        /// <inheritdoc />
        public override object? Evaluate(NodeEvaluationContext context, NodePort? output)
            => context.GetInput<float>("A") - context.GetInput<float>("B");
    }
}
