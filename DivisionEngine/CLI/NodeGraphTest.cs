//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Nodes;
using DivisionEngine.Nodes.Math;
using DivisionEngine.Nodes.Values;
using System;
using System.Collections.Generic;
using System.Linq;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Headless regression checks for the node graph model: registry discovery, typed
    /// connections, evaluation, cycle rejection and serialization round trips. Run with
    /// <c>DivisionEngine.Editor.exe --cli nodetest</c>.
    /// </summary>
    internal static class NodeGraphTest
    {
        private static int passed;
        private static int failed;

        /// <summary>Runs the node graph checks.</summary>
        /// <param name="args">CLI arguments (unused).</param>
        /// <returns>True when the command was handled.</returns>
        public static bool Run(string[] args)
        {
            passed = 0;
            failed = 0;
            Console.WriteLine("divisioncli nodetest: node graph model checks");

            Check("registry discovers built-in nodes", RegistryDiscoversNodes);
            Check("float + add evaluates", AddEvaluates);
            Check("numeric math nodes evaluate floats and vectors", NumericMathNodesEvaluate);
            Check("dot and cross product nodes evaluate vectors", VectorProductNodesEvaluate);
            Check("trig nodes evaluate floats and vectors", TrigNodesEvaluate);
            Check("unconnected inputs use defaults", InputDefaultsEvaluate);
            Check("type incompatible connections are rejected", TypeCompatibilityIsEnforced);
            Check("cycles are rejected", CyclesAreRejected);
            Check("single input connections are replaced", InputsAreReplaced);
            Check("port defaults coerce and clamp", PortDefaultsClamp);
            Check("rotation conversion nodes round-trip", RotationNodesRoundTrip);
            Check("vector4 input node evaluates", Vector4InputEvaluates);
            Check("graph evaluation reports no errors", EvaluateAllSucceeds);
            Check("serialization round trip preserves the graph", SerializationRoundTrips);
            Check("serialization preserves node properties", PropertiesRoundTrip);
            Check("clone deep copies the graph", CloneCopiesGraph);
            Check("unknown node types fail to load", UnknownTypesFail);

            Console.WriteLine();
            Console.WriteLine($"nodetest: {passed} passed, {failed} failed");
            DivisionCLI.SetExitCode(failed == 0 ? 0 : 1);
            return true;
        }

        private static void Check(string name, Func<(bool Success, string? Detail)> test)
        {
            try
            {
                (bool success, string? detail) = test();
                if (success)
                {
                    passed++;
                    Console.WriteLine($"  PASS  {name}");
                }
                else
                {
                    failed++;
                    Console.WriteLine($"  FAIL  {name}: {detail ?? "no detail"}");
                }
            }
            catch (Exception ex)
            {
                failed++;
                Console.WriteLine($"  FAIL  {name}: {ex}");
            }
        }

        private static (bool, string?) RegistryDiscoversNodes()
        {
            IReadOnlyList<NodeTypeRegistration> all = NodeTypeRegistry.All;
            string[] expected =
            [
                "FloatNode", "AddNode", "SubtractNode", "MultiplyNode", "DivideNode",
                "ModuloNode", "RoundNode", "LerpNode", "InverseLerpNode",
                "DotProductNode", "CrossProductNode",
                "SinNode", "CosNode", "TangentNode", "AsinNode", "AcosNode", "AtanNode",
                "Vector3Node", "Vector4Node", "ColorNode",
                "QuaternionToEulerNode", "EulerToQuaternionNode",
            ];
            string[] missing = [.. expected.Where(typeName => !all.Any(r => r.NodeType.Name == typeName))];
            if (missing.Length > 0) return (false, $"missing registrations: {string.Join(", ", missing)}");

            NodeTypeRegistration math = all.First(r => r.NodeType == typeof(MathNode));
            if (!math.Hidden || math.MenuPath != "Math/Math")
                return (false, $"legacy merged Math node is still visible ({math.MenuPath}, hidden={math.Hidden})");
            if (all.First(r => r.NodeType == typeof(AddNode)).Hidden)
                return (false, "AddNode is hidden from the add menu");
            if (all.First(r => r.NodeType == typeof(DivideNode)).Hidden)
                return (false, "DivideNode is hidden from the add menu");

            NodeTypeRegistration sin = all.First(r => r.NodeType == typeof(SinNode));
            if (sin.Hidden || sin.MenuPath != "Math/Trig/Sin")
                return (false, $"Sin is not in the Math/Trig section ({sin.MenuPath}, hidden={sin.Hidden})");

            string[] retired =
            [
                "SdfSphereNode", "SdfBoxNode", "SdfUnionNode", "SdfPreviewNode", "SineWaveNode",
            ];
            string[] stillPresent = [.. retired.Where(typeName => all.Any(r => r.NodeType.Name == typeName))];
            if (stillPresent.Length > 0)
                return (false, $"retired nodes are still registered: {string.Join(", ", stillPresent)}");

            NodeTypeRegistration? add = all.First(r => r.NodeType == typeof(AddNode));
            if (add.MenuPath != "Math/Add") return (false, $"unexpected menu path {add.MenuPath}");
            if (!NodeTypeRegistry.TryCreate(add.TypeId, out Node? node, out string? error))
                return (false, error);
            return (node is AddNode, null);
        }

        private static (bool, string?) VectorProductNodesEvaluate()
        {
            static Vector3Node MakeVector(float x, float y, float z)
            {
                Vector3Node node = new();
                node.Inputs[0].DefaultValue = x;
                node.Inputs[1].DefaultValue = y;
                node.Inputs[2].DefaultValue = z;
                return node;
            }

            NodeGraph graph = new("vector-products");
            Vector3Node left = MakeVector(1f, 2f, 3f);
            Vector3Node right = MakeVector(4f, 5f, 6f);
            DotProductNode dot = new();
            CrossProductNode cross = new();
            graph.AddNode(left);
            graph.AddNode(right);
            graph.AddNode(dot);
            graph.AddNode(cross);
            if (!graph.TryConnect(left.Outputs[0], dot.FindPort("A", NodePortDirection.Input),
                    out _, out string? error) ||
                !graph.TryConnect(right.Outputs[0], dot.FindPort("B", NodePortDirection.Input),
                    out _, out error) ||
                !graph.TryConnect(left.Outputs[0], cross.FindPort("A", NodePortDirection.Input),
                    out _, out error) ||
                !graph.TryConnect(right.Outputs[0], cross.FindPort("B", NodePortDirection.Input),
                    out _, out error))
                return (false, error);
            if (!graph.TryEvaluateOutput(dot.Outputs[0], out object? dotValue, out error))
                return (false, error);
            if (dotValue is not float dotResult || MathF.Abs(dotResult - 32f) > 1e-5f)
                return (false, $"Dot product returned {dotValue}, expected 32");
            if (dot.ResolveOutputDataType(dot.Outputs[0]).Kind != NodeValueKind.Float)
                return (false, "dot product output did not resolve to Float");
            if (!graph.TryEvaluateOutput(cross.Outputs[0], out object? crossValue, out error))
                return (false, error);
            if (cross.ResolveOutputDataType(cross.Outputs[0]).Kind != NodeValueKind.Vector3)
                return (false, "cross product output did not resolve to Vector3");
            if (crossValue is not float3 crossResult ||
                MathF.Abs(crossResult.x + 3f) > 1e-5f ||
                MathF.Abs(crossResult.y - 6f) > 1e-5f ||
                MathF.Abs(crossResult.z + 3f) > 1e-5f)
                return (false, $"Cross product returned {crossValue}, expected (-3, 6, -3)");

            // Products also work when inputs are defaulted on the node itself.
            DotProductNode defaults = new();
            CrossProductNode defaultCross = new();
            graph.AddNode(defaults);
            graph.AddNode(defaultCross);
            if (!graph.TryEvaluateOutput(defaults.Outputs[0], out object? defaultDot, out error) ||
                defaultDot is not float defaultDotResult || MathF.Abs(defaultDotResult) > 1e-5f)
                return (false, $"default dot product returned {defaultDot}");
            if (!graph.TryEvaluateOutput(defaultCross.Outputs[0], out object? defaultCrossValue, out error) ||
                defaultCrossValue is not float3 defaultCrossResult ||
                MathF.Abs(defaultCrossResult.z - 1f) > 1e-5f)
                return (false, $"default cross product returned {defaultCrossValue}");
            return (true, null);
        }

        private static (bool, string?) TrigNodesEvaluate()
        {
            static (bool, string?) Unary(NumericMathNode math, float input, float expected, float tolerance)
            {
                NodeGraph graph = new("trig-float");
                FloatNode value = new() { Value = input };
                graph.AddNode(value);
                graph.AddNode(math);
                if (!graph.TryConnect(value.Outputs[0],
                        math.FindPort("Value", NodePortDirection.Input), out _, out string? error) ||
                    !graph.TryEvaluateOutput(math.Outputs[0], out object? result, out error))
                    return (false, $"{math.Name}: {error}");
                return (result is float actual && MathF.Abs(actual - expected) <= tolerance,
                    $"{math.Name}({input}) expected {expected}, got {result}");
            }

            foreach ((bool ok, string? error) in new[]
                     {
                         Unary(new SinNode(), 0f, 0f, 1e-6f),
                         Unary(new CosNode(), 0f, 1f, 1e-6f),
                         Unary(new TangentNode(), 0f, 0f, 1e-6f),
                         Unary(new AsinNode(), 0f, 0f, 1e-6f),
                         Unary(new AcosNode(), 0f, MathF.PI * 0.5f, 1e-6f),
                         Unary(new AtanNode(), 0f, 0f, 1e-6f),
                         Unary(new AsinNode(), 2f, MathF.PI * 0.5f, 1e-6f),
                     })
                if (!ok) return (false, error);

            NodeGraph vectorGraph = new("trig-vector");
            Vector3Node vector = new();
            vector.Inputs[0].DefaultValue = 0f;
            vector.Inputs[1].DefaultValue = MathF.PI * 0.5f;
            vector.Inputs[2].DefaultValue = MathF.PI;
            SinNode sin = new();
            vectorGraph.AddNode(vector);
            vectorGraph.AddNode(sin);
            if (!vectorGraph.TryConnect(vector.Outputs[0],
                    sin.FindPort("Value", NodePortDirection.Input), out _, out string? vectorError) ||
                !vectorGraph.TryEvaluateOutput(sin.Outputs[0], out object? vectorValue, out vectorError))
                return (false, vectorError);
            if (sin.ResolveOutputDataType(sin.Outputs[0]).Kind != NodeValueKind.Vector3)
                return (false, "Sin vector output did not resolve to Vector3");
            if (vectorValue is not float3 resultVector ||
                MathF.Abs(resultVector.x) > 1e-5f ||
                MathF.Abs(resultVector.y - 1f) > 1e-5f ||
                MathF.Abs(resultVector.z) > 1e-5f)
                return (false, $"Sin vector returned {vectorValue}");
            return (true, null);
        }

        private static (bool, string?) NumericMathNodesEvaluate()
        {
            static Vector3Node MakeVector(float x, float y, float z)
            {
                Vector3Node node = new();
                node.Inputs[0].DefaultValue = x;
                node.Inputs[1].DefaultValue = y;
                node.Inputs[2].DefaultValue = z;
                return node;
            }

            static (bool, string?) FloatBinary(NumericMathNode math, float a, float b, float expected)
            {
                NodeGraph graph = new("numeric-float");
                FloatNode left = new() { Value = a };
                FloatNode right = new() { Value = b };
                graph.AddNode(left);
                graph.AddNode(right);
                graph.AddNode(math);
                if (!graph.TryConnect(left.Outputs[0],
                        math.FindPort("A", NodePortDirection.Input), out _, out string? error) ||
                    !graph.TryConnect(right.Outputs[0],
                        math.FindPort("B", NodePortDirection.Input), out _, out error))
                    return (false, $"{math.Name}: {error}");
                if (!graph.TryEvaluateOutput(math.Outputs[0], out object? value, out error))
                    return (false, $"{math.Name}: {error}");
                return (value is float result && MathF.Abs(result - expected) < 1e-5f,
                    $"{math.Name}: expected {expected}, got {value}");
            }

            static (bool, string?) VectorBinary(NumericMathNode math, float3 a, float3 b, float3 expected)
            {
                NodeGraph graph = new("numeric-vector");
                Vector3Node left = MakeVector(a.x, a.y, a.z);
                Vector3Node right = MakeVector(b.x, b.y, b.z);
                graph.AddNode(left);
                graph.AddNode(right);
                graph.AddNode(math);
                if (!graph.TryConnect(left.Outputs[0],
                        math.FindPort("A", NodePortDirection.Input), out _, out string? error) ||
                    !graph.TryConnect(right.Outputs[0],
                        math.FindPort("B", NodePortDirection.Input), out _, out error))
                    return (false, $"{math.Name}: {error}");
                if (!graph.TryEvaluateOutput(math.Outputs[0], out object? value, out error))
                    return (false, $"{math.Name}: {error}");
                if (math.ResolveOutputDataType(math.Outputs[0]).Kind != NodeValueKind.Vector3)
                    return (false, $"{math.Name}: output did not resolve to Vector3");
                return (value is float3 result &&
                        MathF.Abs(result.x - expected.x) < 1e-5f &&
                        MathF.Abs(result.y - expected.y) < 1e-5f &&
                        MathF.Abs(result.z - expected.z) < 1e-5f,
                    $"{math.Name}: expected ({expected.x}, {expected.y}, {expected.z}), got {value}");
            }

            (bool Ok, string? Error)[] checks =
            [
                FloatBinary(new AddNode(), 2f, 3f, 5f),
                FloatBinary(new SubtractNode(), 2f, 3f, -1f),
                FloatBinary(new MultiplyNode(), 2f, 3f, 6f),
                FloatBinary(new DivideNode(), 6f, 4f, 1.5f),
                FloatBinary(new ModuloNode(), 7f, 4f, 3f),
                VectorBinary(new AddNode(), new float3(6, 8, 10), new float3(3, 2, 4),
                    new float3(9, 10, 14)),
                VectorBinary(new SubtractNode(), new float3(6, 8, 10), new float3(3, 2, 4),
                    new float3(3, 6, 6)),
                VectorBinary(new MultiplyNode(), new float3(6, 8, 10), new float3(3, 2, 4),
                    new float3(18, 16, 40)),
                VectorBinary(new DivideNode(), new float3(6, 8, 10), new float3(3, 2, 4),
                    new float3(2, 4, 2.5f)),
                VectorBinary(new ModuloNode(), new float3(7, 8, 10), new float3(4, 3, 4),
                    new float3(3, 2, 2)),
            ];
            foreach ((bool ok, string? error) in checks)
                if (!ok) return (false, error);

            // Round a vector component-wise.
            NodeGraph roundGraph = new("round-vector");
            Vector3Node roundInput = MakeVector(1.4f, 2.6f, -1.7f);
            RoundNode round = new();
            roundGraph.AddNode(roundInput);
            roundGraph.AddNode(round);
            if (!roundGraph.TryConnect(roundInput.Outputs[0],
                    round.FindPort("Value", NodePortDirection.Input), out _, out string? roundError))
                return (false, roundError);
            if (!roundGraph.TryEvaluateOutput(round.Outputs[0], out object? rounded, out roundError))
                return (false, roundError);
            if (rounded is not float3 roundedVector ||
                MathF.Abs(roundedVector.x - 1f) > 1e-5f ||
                MathF.Abs(roundedVector.y - 3f) > 1e-5f ||
                MathF.Abs(roundedVector.z + 2f) > 1e-5f)
                return (false, $"Round vector returned {rounded}");

            // Lerp and inverse lerp with a vector target and scalar parameter.
            static (bool, string?) LerpVectors(NumericMathNode math, string parameterName, float parameter,
                float3 expected)
            {
                NodeGraph graph = new("lerp-vector");
                Vector3Node a = MakeVector(0f, 10f, 20f);
                Vector3Node b = MakeVector(10f, 20f, 40f);
                graph.AddNode(a);
                graph.AddNode(b);
                graph.AddNode(math);
                if (!graph.TryConnect(a.Outputs[0],
                        math.FindPort("A", NodePortDirection.Input), out _, out string? error) ||
                    !graph.TryConnect(b.Outputs[0],
                        math.FindPort("B", NodePortDirection.Input), out _, out error))
                    return (false, $"{math.Name}: {error}");
                NodePort? parameterPort = math.FindPort(parameterName, NodePortDirection.Input);
                if (parameterPort is null) return (false, $"{math.Name}: missing {parameterName} port");
                parameterPort.DefaultValue = parameter;
                if (!graph.TryEvaluateOutput(math.Outputs[0], out object? value, out error))
                    return (false, $"{math.Name}: {error}");
                return (value is float3 result &&
                        MathF.Abs(result.x - expected.x) < 1e-5f &&
                        MathF.Abs(result.y - expected.y) < 1e-5f &&
                        MathF.Abs(result.z - expected.z) < 1e-5f,
                    $"{math.Name}: expected {expected}, got {value}");
            }
            foreach ((bool ok, string? error) in new[]
                     {
                         LerpVectors(new LerpNode(), "T", 0.5f, new float3(5f, 15f, 30f)),
                         LerpVectors(new InverseLerpNode(), "Value", 5f,
                             new float3(0.5f, -0.5f, -0.75f)),
                     })
                if (!ok) return (false, error);

            // Float4 vectors follow the same component-wise path and resolve their type.
            NodeGraph vector4Graph = new("numeric-float4");
            Vector4Node vector4Input = new();
            vector4Input.Inputs[0].DefaultValue = 1f;
            vector4Input.Inputs[1].DefaultValue = 2f;
            vector4Input.Inputs[2].DefaultValue = 3f;
            vector4Input.Inputs[3].DefaultValue = 4f;
            AddNode vector4Add = new();
            vector4Graph.AddNode(vector4Input);
            vector4Graph.AddNode(vector4Add);
            if (!vector4Graph.TryConnect(vector4Input.Outputs[0],
                    vector4Add.FindPort("A", NodePortDirection.Input), out _, out string? vector4Error) ||
                !vector4Graph.TryEvaluateOutput(vector4Add.Outputs[0],
                    out object? vector4Value, out vector4Error))
                return (false, vector4Error);
            if (vector4Add.ResolveOutputDataType(vector4Add.Outputs[0]).Kind != NodeValueKind.Vector4 ||
                vector4Value is not float4 vector4Result ||
                MathF.Abs(vector4Result.x - 1f) > 1e-5f ||
                MathF.Abs(vector4Result.y - 2f) > 1e-5f ||
                MathF.Abs(vector4Result.z - 3f) > 1e-5f ||
                MathF.Abs(vector4Result.w - 4f) > 1e-5f)
                return (false, $"float4 math returned {vector4Value}");

            // A polymorphic vector result feeding a concrete float port is coerced.
            NodeGraph coerceGraph = new("numeric-coerce");            AddNode add = new();
            Vector3Node vector = MakeVector(1f, 2f, 3f);
            Vector4Node sink = new();
            coerceGraph.AddNode(vector);
            coerceGraph.AddNode(add);
            coerceGraph.AddNode(sink);
            if (!coerceGraph.TryConnect(vector.Outputs[0], add.FindPort("A", NodePortDirection.Input),
                    out _, out string? coerceError) ||
                !coerceGraph.TryConnect(add.Outputs[0], sink.FindPort("X", NodePortDirection.Input),
                    out _, out coerceError))
                return (false, coerceError);
            if (!coerceGraph.TryEvaluateOutput(sink.Outputs[0], out object? sinkValue, out coerceError))
                return (false, coerceError);
            if (sinkValue is not float4 sinkVector || MathF.Abs(sinkVector.x - 1f) > 1e-5f)
                return (false, $"numeric output was not coerced to the float input (got {sinkValue})");

            return (true, null);
        }

        private static (bool, string?) AddEvaluates()
        {
            NodeGraph graph = new("add-test");
            FloatNode a = new() { Value = 2.5f };
            FloatNode b = new() { Value = 3.25f };
            AddNode add = new();
            graph.AddNode(a);
            graph.AddNode(b);
            graph.AddNode(add);

            if (!graph.TryConnect(a.Outputs[0], add.Inputs[0], out _, out string? error))
                return (false, error);
            if (!graph.TryConnect(b.Outputs[0], add.Inputs[1], out _, out error))
                return (false, error);

            if (!graph.TryEvaluateOutput(add.Outputs[0], out object? value, out error))
                return (false, error);
            return (value is float result && MathF.Abs(result - 5.75f) < 1e-5f,
                $"expected 5.75, got {value}");
        }

        private static (bool, string?) InputDefaultsEvaluate()
        {
            NodeGraph graph = new("defaults");
            AddNode add = new();
            graph.AddNode(add);
            add.Inputs[0].DefaultValue = 1.5f;
            add.Inputs[1].DefaultValue = 2f;
            if (!graph.TryEvaluateOutput(add.Outputs[0], out object? value, out string? error))
                return (false, error);
            return (value is float result && MathF.Abs(result - 3.5f) < 1e-5f, $"expected 3.5, got {value}");
        }

        private static (bool, string?) TypeCompatibilityIsEnforced()
        {
            NodeGraph graph = new("types");
            ColorNode color = new();
            AddNode add = new();
            graph.AddNode(color);
            graph.AddNode(add);
            bool connected = graph.TryConnect(color.Outputs[0], add.Inputs[0], out _, out string? error);
            return (!connected && error is not null && error.Contains("cannot connect", StringComparison.OrdinalIgnoreCase),
                $"expected a type error, got connected={connected}, error={error}");
        }

        private static (bool, string?) CyclesAreRejected()
        {
            NodeGraph graph = new("cycles");
            AddNode first = new();
            AddNode second = new();
            graph.AddNode(first);
            graph.AddNode(second);
            if (!graph.TryConnect(first.Outputs[0], second.Inputs[0], out _, out string? error))
                return (false, error);
            bool connected = graph.TryConnect(second.Outputs[0], first.Inputs[0], out _, out error);
            return (!connected && error is not null && error.Contains("cycle", StringComparison.OrdinalIgnoreCase),
                $"expected a cycle error, got connected={connected}, error={error}");
        }

        private static (bool, string?) InputsAreReplaced()
        {
            NodeGraph graph = new("replace");
            FloatNode first = new() { Value = 1f };
            FloatNode second = new() { Value = 9f };
            AddNode add = new();
            graph.AddNode(first);
            graph.AddNode(second);
            graph.AddNode(add);
            graph.TryConnect(first.Outputs[0], add.Inputs[0], out _, out _);
            graph.TryConnect(second.Outputs[0], add.Inputs[0], out _, out _);
            if (graph.GetInputConnections(add.Inputs[0]).Count != 1)
                return (false, "expected exactly one connection on the input");
            if (!graph.TryEvaluateOutput(add.Outputs[0], out object? value, out string? error))
                return (false, error);
            return (value is float result && MathF.Abs(result - 9f) < 1e-5f, $"expected 9, got {value}");
        }

        private static (bool, string?) PortDefaultsClamp()
        {
            NodeGraph graph = new("clamp");
            AddNode add = new();
            graph.AddNode(add);
            NodePort port = add.FindPort("A", NodePortDirection.Input)!;
            return (Math.Abs(port.ClampNumeric(-2_000_000) - (-1_000_000)) < 1e-5,
                $"clamp gave {port.ClampNumeric(-2_000_000)}");
        }

        private static (bool, string?) RotationNodesRoundTrip()
        {
            // Euler degrees -> quaternion -> Euler degrees must return the input angles.
            NodeGraph graph = new("rotation");
            Vector3Node euler = new() { Name = "Euler" };
            euler.FindPort("X", NodePortDirection.Input)!.DefaultValue = 45f;
            euler.FindPort("Y", NodePortDirection.Input)!.DefaultValue = 30f;
            euler.FindPort("Z", NodePortDirection.Input)!.DefaultValue = 15f;
            EulerToQuaternionNode toQuaternion = new();
            QuaternionToEulerNode toEuler = new();
            graph.AddNode(euler);
            graph.AddNode(toQuaternion);
            graph.AddNode(toEuler);
            if (!graph.TryConnect(euler.Outputs[0], toQuaternion.FindPort("Euler", NodePortDirection.Input),
                    out _, out string? error))
                return (false, error);
            if (!graph.TryConnect(toQuaternion.Outputs[0],
                    toEuler.FindPort("Quaternion", NodePortDirection.Input), out _, out error))
                return (false, error);

            if (!graph.TryEvaluateOutput(toQuaternion.Outputs[0], out object? quaternion, out error))
                return (false, error);
            if (quaternion is not float4 q) return (false, $"expected a float4 quaternion, got {quaternion}");
            if (MathF.Abs(q.w - 0.8925f) > 0.01f) return (false, $"unexpected quaternion {q}");

            if (!graph.TryEvaluateOutput(toEuler.Outputs[0], out object? roundTripped, out error))
                return (false, error);
            if (roundTripped is not float3 angles) return (false, "expected a float3 Euler result");
            return (MathF.Abs(angles.x - 45f) < 0.01f &&
                    MathF.Abs(angles.y - 30f) < 0.01f &&
                    MathF.Abs(angles.z - 15f) < 0.01f,
                $"round-trip gave {angles.x}, {angles.y}, {angles.z}");
        }

        private static (bool, string?) Vector4InputEvaluates()
        {
            Vector4Node vector = new();
            vector.FindPort("X", NodePortDirection.Input)!.DefaultValue = 1f;
            vector.FindPort("Y", NodePortDirection.Input)!.DefaultValue = 2f;
            vector.FindPort("Z", NodePortDirection.Input)!.DefaultValue = 3f;
            vector.FindPort("W", NodePortDirection.Input)!.DefaultValue = 4f;
            NodeGraph graph = new("vector4");
            graph.AddNode(vector);
            if (!graph.TryEvaluateOutput(vector.Outputs[0], out object? value, out string? error))
                return (false, error);
            return (value is float4 result && result.x == 1f && result.y == 2f && result.z == 3f && result.w == 4f,
                $"unexpected vector4 {value}");
        }

        private static (bool, string?) EvaluateAllSucceeds()
        {
            NodeGraph graph = new("all");
            FloatNode a = new() { Value = 1f };
            FloatNode b = new() { Value = 2f };
            AddNode add = new();
            graph.AddNode(a);
            graph.AddNode(b);
            graph.AddNode(add);
            graph.TryConnect(a.Outputs[0], add.Inputs[0], out _, out _);
            graph.TryConnect(b.Outputs[0], add.Inputs[1], out _, out _);

            NodeGraphEvaluationResult result = graph.EvaluateAll();
            return (result.Succeeded && result.NodesEvaluated == 3,
                $"success={result.Succeeded}, nodes={result.NodesEvaluated}, errors={string.Join("; ", result.Errors)}");
        }

        private static (bool, string?) SerializationRoundTrips()
        {
            NodeGraph graph = BuildMixedGraph();
            string json = NodeGraphSerializer.Serialize(graph);
            if (!json.Contains("\"version\"", StringComparison.Ordinal))
                return (false, "serialized payload has no version field");

            NodeGraph restored = NodeGraphSerializer.Deserialize(json);
            if (restored.Nodes.Count != graph.Nodes.Count)
                return (false, $"node count {restored.Nodes.Count} != {graph.Nodes.Count}");
            if (restored.Connections.Count != graph.Connections.Count)
                return (false, $"connection count {restored.Connections.Count} != {graph.Connections.Count}");

            Node? restoredAdd = restored.Nodes.FirstOrDefault(n => n is AddNode);
            if (restoredAdd is null) return (false, "AddNode missing after load");
            if (!restored.TryEvaluateOutput(restoredAdd.Outputs[0], out object? value, out string? error))
                return (false, error);
            if (value is not float result || MathF.Abs(result - 5.75f) > 1e-5f)
                return (false, $"expected 5.75 after load, got {value}");

            Node? restoredVector = restored.Nodes.FirstOrDefault(n => n is Vector3Node);
            if (restoredVector is null) return (false, "Vector3Node missing after load");
            if (!restored.TryEvaluateOutput(restoredVector.Outputs[0], out object? vectorValue, out error))
                return (false, error);
            return (vectorValue is float3 vector && MathF.Abs(vector.x - 1f) < 1e-5f,
                $"expected a float3 after load, got {vectorValue?.GetType().Name ?? "null"}");
        }

        private static (bool, string?) PropertiesRoundTrip()
        {
            NodeGraph graph = new("properties");
            FloatNode constant = new() { Value = 7.25f, X = 12, Y = 34 };
            graph.AddNode(constant);
            NodeGraph restored = NodeGraphSerializer.Deserialize(NodeGraphSerializer.Serialize(graph));
            FloatNode? loaded = restored.Nodes.OfType<FloatNode>().FirstOrDefault();
            if (loaded is null) return (false, "FloatNode missing");
            return (MathF.Abs(loaded.Value - 7.25f) < 1e-5f && Math.Abs(loaded.X - 12) < 1e-6,
                $"value={loaded.Value}, x={loaded.X}");
        }

        private static (bool, string?) CloneCopiesGraph()
        {
            NodeGraph graph = BuildMixedGraph();
            NodeGraph clone = NodeGraphSerializer.Clone(graph);
            if (clone.Nodes.Count != graph.Nodes.Count) return (false, "node count mismatch");
            if (ReferenceEquals(clone.Nodes[0], graph.Nodes[0])) return (false, "clone shares node instances");
            return (true, null);
        }

        private static (bool, string?) UnknownTypesFail()
        {
            const string json = """
                {
                  "version": 1,
                  "id": "test",
                  "name": "test",
                  "nodes": [
                    { "id": "1", "type": "Example.DoesNotExist", "name": "Missing", "x": 0, "y": 0, "inputs": [], "properties": {} }
                  ],
                  "connections": []
                }
                """;
            try
            {
                NodeGraphSerializer.Deserialize(json);
                return (false, "expected a NodeGraphSerializationException");
            }
            catch (NodeGraphSerializationException ex)
            {
                return (ex.Details.Any(d => d.Contains("Unknown node type", StringComparison.OrdinalIgnoreCase)), ex.Message);
            }
        }

        private static NodeGraph BuildMixedGraph()
        {
            NodeGraph graph = new("mixed");
            FloatNode a = new() { Value = 2.5f, X = 10, Y = 20 };
            FloatNode b = new() { Value = 3.25f, X = 10, Y = 100 };
            AddNode add = new() { X = 300, Y = 50 };
            Vector3Node vector = new() { X = 300, Y = 240 };
            vector.FindPort("X", NodePortDirection.Input)!.DefaultValue = 1f;
            graph.AddNode(a);
            graph.AddNode(b);
            graph.AddNode(add);
            graph.AddNode(vector);
            graph.TryConnect(a.Outputs[0], add.Inputs[0], out _, out _);
            graph.TryConnect(b.Outputs[0], add.Inputs[1], out _, out _);
            return graph;
        }
    }
}
