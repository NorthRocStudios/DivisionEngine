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
            Check("merged math node evaluates every operation", MathNodeOperationsEvaluate);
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
                "FloatNode", "MathNode", "AddNode", "MultiplyNode", "SubtractNode",
                "Vector3Node", "Vector4Node", "ColorNode",
                "QuaternionToEulerNode", "EulerToQuaternionNode",
            ];
            string[] missing = [.. expected.Where(typeName => !all.Any(r => r.NodeType.Name == typeName))];
            if (missing.Length > 0) return (false, $"missing registrations: {string.Join(", ", missing)}");

            NodeTypeRegistration math = all.First(r => r.NodeType == typeof(MathNode));
            if (math.Hidden || math.MenuPath != "Math/Math")
                return (false, $"unexpected merged Math registration ({math.MenuPath}, hidden={math.Hidden})");
            if (!all.First(r => r.NodeType == typeof(AddNode)).Hidden)
                return (false, "superseded AddNode is still visible in the add menu");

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

        private static (bool, string?) MathNodeOperationsEvaluate()
        {
            (ArithmeticOperation Operation, float Expected)[] cases =
            [
                (ArithmeticOperation.Add, 5f),
                (ArithmeticOperation.Subtract, -1f),
                (ArithmeticOperation.Multiply, 6f),
            ];
            foreach ((ArithmeticOperation operation, float expected) in cases)
            {
                NodeGraph graph = new("math-test");
                FloatNode a = new() { Value = 2f };
                FloatNode b = new() { Value = 3f };
                MathNode math = new() { Operation = operation };
                graph.AddNode(a);
                graph.AddNode(b);
                graph.AddNode(math);
                if (!graph.TryConnect(a.Outputs[0], math.FindPort("A", NodePortDirection.Input),
                        out _, out string? error) ||
                    !graph.TryConnect(b.Outputs[0], math.FindPort("B", NodePortDirection.Input),
                        out _, out error))
                    return (false, error);
                if (!graph.TryEvaluateOutput(math.Outputs[0], out object? value, out error))
                    return (false, error);
                if (value is not float result || MathF.Abs(result - expected) > 1e-5f)
                    return (false, $"{operation}: expected {expected}, got {value}");
            }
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
