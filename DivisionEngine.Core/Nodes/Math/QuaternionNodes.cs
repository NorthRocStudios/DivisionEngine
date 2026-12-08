//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.MathUtilities;

namespace DivisionEngine.Nodes.Math
{
    /// <summary>
    /// Converts a quaternion rotation to XYZ Euler angles in degrees.
    /// </summary>
    [NodeMenuItem("Math/Quaternion to Euler",
        Description = "Converts a quaternion (x, y, z, w) to Euler angles in degrees.",
        Icon = "Rotate360")]
    public sealed class QuaternionToEulerNode : Node
    {
        /// <summary>Creates a quaternion-to-Euler node.</summary>
        public QuaternionToEulerNode()
        {
            Name = "Quaternion to Euler";
            AddInput("Quaternion", NodeDataType.Vector4, new float4(0f, 0f, 0f, 1f),
                tooltip: "Rotation quaternion in (x, y, z, w) order.");
            AddOutput("Euler", NodeDataType.Vector3,
                "XYZ Euler angles in degrees.");
        }

        /// <inheritdoc />
        public override object? Evaluate(NodeEvaluationContext context, NodePort? output)
        {
            float4 quaternion = context.GetInput("Quaternion") as float4? ?? new float4(0f, 0f, 0f, 1f);
            float3 radians = quaternion.Normalize().QuaternionToEuler();
            float toDegrees = DivisionEngine.MathUtilities.Math.Rad2Deg;
            return new float3(radians.x * toDegrees, radians.y * toDegrees, radians.z * toDegrees);
        }
    }

    /// <summary>
    /// Converts XYZ Euler angles in degrees to a quaternion rotation.
    /// </summary>
    [NodeMenuItem("Math/Euler to Quaternion",
        Description = "Converts Euler angles in degrees (X, Y, Z order) to a quaternion.",
        Icon = "Rotate360")]
    public sealed class EulerToQuaternionNode : Node
    {
        /// <summary>Creates an Euler-to-quaternion node.</summary>
        public EulerToQuaternionNode()
        {
            Name = "Euler to Quaternion";
            AddInput("Euler", NodeDataType.Vector3, new float3(0f, 0f, 0f),
                tooltip: "XYZ Euler angles in degrees.");
            AddOutput("Quaternion", NodeDataType.Vector4,
                "Rotation quaternion in (x, y, z, w) order.");
        }

        /// <inheritdoc />
        public override object? Evaluate(NodeEvaluationContext context, NodePort? output)
        {
            float3 degrees = context.GetInput("Euler") as float3? ?? new float3(0f, 0f, 0f);
            float toRadians = DivisionEngine.MathUtilities.Math.Deg2Rad;
            float3 radians = new(degrees.x * toRadians, degrees.y * toRadians, degrees.z * toRadians);
            return radians.EulerToQuaternion();
        }
    }
}
