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
using Material.Icons;

namespace DivisionEngine.Editor.ViewModels
{
    /// <summary>
    /// The default node editor example. It is a plain node graph using only the base
    /// value, math and input nodes that are shared by every node editor; geometry
    /// operators live exclusively in the Geometry Editor.
    /// </summary>
    public sealed class NodeEditorExampleViewModel : NodeEditorWindowViewModel
    {
        /// <summary>Builds the example graph.</summary>
        public NodeEditorExampleViewModel() : base("Node Editor (Example)")
        {
            Title = "Node Editor (Example)";
            Icon = MaterialIconKind.GraphOutline;
            BuildSampleGraph();
        }

        private void BuildSampleGraph()
        {
            NodeGraph graph = new("Node Editor (Example)");

            FloatNode a = new() { Name = "A", Value = 2.5f, X = 40, Y = 60 };
            FloatNode b = new() { Name = "B", Value = 1.25f, X = 40, Y = 190 };
            MathNode math = new() { Name = "Math", X = 320, Y = 110 };
            Vector3Node euler = new() { Name = "Euler Angles", X = 40, Y = 420 };
            euler.FindPort("X", NodePortDirection.Input)!.DefaultValue = 45f;
            euler.FindPort("Y", NodePortDirection.Input)!.DefaultValue = 30f;
            euler.FindPort("Z", NodePortDirection.Input)!.DefaultValue = 15f;
            EulerToQuaternionNode toQuaternion = new() { Name = "Euler to Quaternion", X = 340, Y = 420 };
            QuaternionToEulerNode toEuler = new() { Name = "Quaternion to Euler", X = 640, Y = 420 };
            Vector4Node vector4 = new() { Name = "Vector 4", X = 940, Y = 420 };

            graph.AddNode(a);
            graph.AddNode(b);
            graph.AddNode(math);
            graph.AddNode(euler);
            graph.AddNode(toQuaternion);
            graph.AddNode(toEuler);
            graph.AddNode(vector4);

            graph.TryConnect(a.Outputs[0], math.FindPort("A", NodePortDirection.Input), out _, out _);
            graph.TryConnect(b.Outputs[0], math.FindPort("B", NodePortDirection.Input), out _, out _);
            graph.TryConnect(euler.Outputs[0],
                toQuaternion.FindPort("Euler", NodePortDirection.Input), out _, out _);
            graph.TryConnect(toQuaternion.Outputs[0],
                toEuler.FindPort("Quaternion", NodePortDirection.Input), out _, out _);

            SetGraphModel(graph, markDirty: false, resetHistory: true);
            StatusText = "Base nodes only. Right-click or press Space to add a node; open the Geometry Editor for geometry operators.";
        }
    }
}
