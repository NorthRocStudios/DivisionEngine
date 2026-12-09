//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using System;

namespace DivisionEngine.Nodes
{
    /// <summary>
    /// Converts values flowing through node connections into the receiving port's
    /// concrete type. Polymorphic numeric outputs can feed float or vector inputs; the
    /// graph converts them here so every node receives the type its port declares.
    /// </summary>
    public static class NodeValueCoercion
    {
        /// <summary>Converts a value to a port's data type when the conversion is defined.</summary>
        /// <param name="value">Raw upstream value.</param>
        /// <param name="target">Data type of the receiving input port.</param>
        /// <returns>The converted value, or the original value when no conversion applies.</returns>
        public static object? Coerce(object? value, NodeDataType target)
        {
            if (value is null) return null;
            if (target.Kind is NodeValueKind.Any or NodeValueKind.Numeric or
                NodeValueKind.Object or NodeValueKind.Sdf or NodeValueKind.Material or
                NodeValueKind.Audio or NodeValueKind.Texture)
                return value;

            return target.Kind switch
            {
                NodeValueKind.Float => ToFloat(value, 0f),
                NodeValueKind.Int => value is int ? value : (int)ToFloat(value, 0f),
                NodeValueKind.Bool => value is bool ? value : ToFloat(value, 0f) != 0f,
                NodeValueKind.Vector2 => ToVector2(value, value),
                NodeValueKind.Vector3 => ToVector3(value, value),
                NodeValueKind.Vector4 or NodeValueKind.Color => ToVector4(value, value),
                _ => value,
            };
        }

        private static float ToFloat(object value, object fallback)
        {
            return value switch
            {
                float f => f,
                int i => i,
                float2 v => v.x,
                float3 v => v.x,
                float4 v => v.x,
                _ => Convert.ToSingle(fallback, System.Globalization.CultureInfo.InvariantCulture),
            };
        }

        private static object ToVector2(object value, object fallback)
        {
            return value switch
            {
                float2 v => v,
                float3 v => new float2(v.x, v.y),
                float4 v => new float2(v.x, v.y),
                float f => new float2(f, f),
                int i => new float2(i, i),
                _ => fallback,
            };
        }

        private static object ToVector3(object value, object fallback)
        {
            return value switch
            {
                float3 v => v,
                float2 v => new float3(v.x, v.y, 0f),
                float4 v => new float3(v.x, v.y, v.z),
                float f => new float3(f, f, f),
                int i => new float3(i, i, i),
                _ => fallback,
            };
        }

        private static object ToVector4(object value, object fallback)
        {
            return value switch
            {
                float4 v => v,
                float3 v => new float4(v.x, v.y, v.z, 0f),
                float2 v => new float4(v.x, v.y, 0f, 0f),
                float f => new float4(f, f, f, f),
                int i => new float4(i, i, i, i),
                _ => fallback,
            };
        }
    }
}
