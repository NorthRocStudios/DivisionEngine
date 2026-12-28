//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
namespace DivisionEngine.Nodes.Math
{
    /// <summary>Returns the scalar dot product of two numbers or vectors.</summary>
    [NodeMenuItem("Math/Dot Product",
        Description = "Returns the scalar dot product of two numbers or vectors.",
        Icon = "VectorPoint")]
    public sealed class DotProductNode : Node
    {
        /// <summary>Creates a dot product node.</summary>
        public DotProductNode()
        {
            Name = "Dot Product";
            AddInput("A", NodeDataType.Numeric, new float3(1f, 0f, 0f),
                tooltip: "First number or vector. Scalars broadcast and shorter vectors are zero-padded.");
            AddInput("B", NodeDataType.Numeric, new float3(0f, 1f, 0f),
                tooltip: "Second number or vector. Scalars broadcast and shorter vectors are zero-padded.");
            AddOutput("Result", NodeDataType.Float, "Scalar dot product A · B.");
        }

        /// <inheritdoc />
        public override object? Evaluate(NodeEvaluationContext context, NodePort? output)
            => NumericMath.Dot(context.GetInput("A"), context.GetInput("B"));
    }

    /// <summary>Returns the 3D vector cross product A × B.</summary>
    [NodeMenuItem("Math/Cross Product",
        Description = "Returns the vector cross product A × B, perpendicular to both inputs.",
        Icon = "Axis")]
    public sealed class CrossProductNode : Node
    {
        /// <summary>Creates a cross product node.</summary>
        public CrossProductNode()
        {
            Name = "Cross Product";
            AddInput("A", NodeDataType.Numeric, new float3(1f, 0f, 0f),
                tooltip: "First 3D vector. Scalars broadcast, float2 uses z = 0, and float4 ignores w.");
            AddInput("B", NodeDataType.Numeric, new float3(0f, 1f, 0f),
                tooltip: "Second 3D vector. Scalars broadcast, float2 uses z = 0, and float4 ignores w.");
            AddOutput("Result", NodeDataType.Vector3, "Vector A × B.");
        }

        /// <inheritdoc />
        public override object? Evaluate(NodeEvaluationContext context, NodePort? output)
            => NumericMath.Cross(context.GetInput("A"), context.GetInput("B"));
    }
}
