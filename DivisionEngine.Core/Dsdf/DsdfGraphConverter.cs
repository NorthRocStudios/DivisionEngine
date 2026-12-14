//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Nodes;
using DivisionEngine.Nodes.Geometry;

namespace DivisionEngine.Dsdf
{
    /// <summary>Result of building a node graph from a DSDF document.</summary>
    public sealed class DsdfImportResult
    {
        internal DsdfImportResult(NodeGraph graph, List<string> warnings)
        {
            Graph = graph;
            Warnings = warnings;
        }

        /// <summary>The editor graph built from the document.</summary>
        public NodeGraph Graph { get; }

        /// <summary>Non-fatal notes such as unknown opcodes that were degraded.</summary>
        public IReadOnlyList<string> Warnings { get; }
    }

    /// <summary>Result of exporting a node graph to a DSDF document.</summary>
    public sealed class DsdfExportResult
    {
        internal DsdfExportResult(DsdfDocument document, List<string> warnings, int bakedNodeCount)
        {
            Document = document;
            Warnings = warnings;
            BakedNodeCount = bakedNodeCount;
        }

        /// <summary>The exported, validated document.</summary>
        public DsdfDocument Document { get; }

        /// <summary>Non-fatal notes such as unused nodes.</summary>
        public IReadOnlyList<string> Warnings { get; }

        /// <summary>Number of numeric nodes whose values were baked into constants.</summary>
        public int BakedNodeCount { get; }
    }

    /// <summary>
    /// Converts between the editor's <see cref="NodeGraph"/> and the portable DSDF
    /// document model. Import builds a graph straight from a file; export bakes evaluated
    /// constants and produces a validated v0.1 document.
    /// </summary>
    /// <remarks>
    /// The graph is allowed to contain more than the file format: numeric nodes (math,
    /// value constants) can feed parameter ports and are evaluated into constants on
    /// export, and a <see cref="GeometryParameterNode"/> becomes a named control with
    /// target slots. Geometry operators map one to one to opcodes, which is what lets a
    /// graph be built from a file and written back out without a translation table
    /// drifting from the published operator table.
    /// </remarks>
    public static class DsdfGraphConverter
    {
        /// <summary>Builds an editor graph from a parsed and validated document.</summary>
        /// <param name="document">Document to import.</param>
        /// <exception cref="DsdfFormatException">The document cannot be represented.</exception>
        public static DsdfImportResult Import(DsdfDocument document)
        {
            ArgumentNullException.ThrowIfNull(document);
            DsdfValidator.Validate(document);
            NodeTypeRegistry.EnsureAssembly(typeof(DsdfGeometryNode).Assembly);

            List<string> warnings = [];
            NodeGraph graph = new(string.IsNullOrWhiteSpace(document.Metadata.Name)
                ? "Geometry Editor"
                : document.Metadata.Name);

            Node[] created = new Node[document.Nodes.Count];
            for (int i = 0; i < document.Nodes.Count; i++)
            {
                DsdfNode source = document.Nodes[i];
                Node node;
                if (DsdfNodeCatalog.TryCreate(source.Opcode, out Node? typed) && typed is not null)
                {
                    node = typed;
                }
                else
                {
                    // Unknown opcodes degrade to a conservative union of their inputs so
                    // an older editor still opens a newer file (SPEC §3.2).
                    node = new DsdfUnionListNode
                    {
                        Name = $"Unknown 0x{source.Opcode:X4}",
                    };
                    warnings.Add($"Node {i}: unknown opcode 0x{source.Opcode:X4} was imported as a union " +
                                 "of its inputs; re-exporting replaces the operator.");
                }

                if (node is IDsdfGeometryNode geometry)
                {
                    if (source.Parameters.Length > 0 || geometry.Operator.ParameterCount > 0)
                    {
                        try
                        {
                            geometry.ApplyParameters(source.Parameters);
                        }
                        catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentException)
                        {
                            warnings.Add($"Node {i}: could not apply parameters: {ex.Message}");
                        }
                    }
                }

                graph.AddNode(node);
                created[i] = node;
            }

            // Wire shape inputs after every node exists, so arbitrary order is fine.
            for (int i = 0; i < document.Nodes.Count; i++)
            {
                DsdfNode source = document.Nodes[i];
                Node node = created[i];
                if (node is not IDsdfGeometryNode geometry) continue;

                int inputIndex = 0;
                foreach (NodePort shapePort in geometry.ShapeInputPorts)
                {
                    if (shapePort.AllowMultipleConnections)
                    {
                        for (; inputIndex < source.Inputs.Length; inputIndex++)
                        {
                            Node upstream = created[source.Inputs[inputIndex]];
                            if (!graph.TryConnect(upstream.Outputs[0], shapePort, out _, out string? error))
                                warnings.Add($"Node {i}: could not connect input {inputIndex}: {error}");
                        }
                    }
                    else
                    {
                        if (inputIndex >= source.Inputs.Length)
                        {
                            warnings.Add($"Node {i}: not enough shape inputs for {geometry.Operator.Name}.");
                            break;
                        }
                        Node upstream = created[source.Inputs[inputIndex]];
                        if (!graph.TryConnect(upstream.Outputs[0], shapePort, out _, out string? error))
                            warnings.Add($"Node {i}: could not connect input {inputIndex}: {error}");
                        inputIndex++;
                    }
                }
            }

            // Materials are document-level in the format and editor properties on the
            // set_material nodes in the graph.
            foreach (Node node in created)
            {
                if (node is not DsdfSetMaterialNode materialNode) continue;
                int materialIndex = materialNode.MaterialIndex;
                if (materialIndex >= 0 && materialIndex < document.Materials.Count)
                    materialNode.ApplyMaterial(materialIndex, document.Materials[materialIndex]);
                else
                    warnings.Add($"Material index {materialIndex} on '{materialNode.Name}' is not declared; " +
                                 "a default material will be written back.");
            }

            // Controls are reconstructed as parameter nodes wired to their target ports.
            // A control whose targets are all inside multi-component parameter groups
            // (for example one component of a box's half extents) has no wire-level
            // representation in the editor; its values are already baked into the node
            // defaults, so it is reported rather than left dangling.
            int controlNumber = 0;
            foreach (DsdfControl control in document.Controls)
            {
                List<(Node Node, NodePort Port)> targets = [];
                foreach (DsdfControlTarget target in control.Targets)
                {
                    if (target.NodeIndex < 0 || target.NodeIndex >= created.Length) continue;
                    if (created[target.NodeIndex] is not IDsdfGeometryNode geometry) continue;
                    NodePort? port = geometry.GetParameterPort(target.ParamIndex);
                    if (port is null)
                    {
                        warnings.Add($"Control '{control.Name}' targets parameter {target.ParamIndex}, which is " +
                                     "part of a multi-component group; the value was kept as a constant.");
                        continue;
                    }
                    targets.Add((created[target.NodeIndex], port));
                }

                if (targets.Count == 0)
                {
                    warnings.Add($"Control '{control.Name}' has no targets the editor can drive directly; skipped.");
                    continue;
                }

                string baseName = string.IsNullOrWhiteSpace(control.Name)
                    ? $"Control {(++controlNumber).ToString(System.Globalization.CultureInfo.InvariantCulture)}"
                    : control.Name;
                GeometryParameterNode parameter = new()
                {
                    Name = UniqueName(graph, baseName),
                    DefaultValue = control.DefaultValue,
                    Minimum = control.Minimum,
                    Maximum = control.Maximum,
                };
                graph.AddNode(parameter);
                foreach ((Node _, NodePort port) in targets)
                {
                    if (!graph.TryConnect(parameter.Outputs[0], port, out _, out string? error))
                        warnings.Add($"Control '{control.Name}' could not be connected: {error}");
                }
            }

            // The geometry output node is the graph's root marker.
            GeometryOutputNode output = new() { Name = "Geometry Output" };
            graph.AddNode(output);
            string? rootError = null;
            bool attached = document.Root >= 0 && document.Root < created.Length &&
                            graph.TryConnect(created[document.Root].Outputs[0], output.Inputs[0],
                                out _, out rootError);
            if (!attached)
            {
                throw new DsdfFormatException(
                    "The document root could not be attached to the geometry output " +
                    (rootError ?? "because the root node has no output."));
            }

            Layout(graph, created, output);
            if (warnings.Count > 0)
                warnings.Add("Imported with warnings; see the status line for details.");
            return new DsdfImportResult(graph, warnings);
        }

        /// <summary>
        /// Exports a graph as a DSDF document. Numeric upstream nodes are evaluated into
        /// constants, parameter nodes become controls, and material nodes rebuild the
        /// document material table.
        /// </summary>
        /// <param name="graph">Graph to export.</param>
        /// <param name="name">Asset name; defaults to the graph name.</param>
        /// <param name="materialsHint">Optional material table to preserve unused slots.</param>
        /// <param name="boundsHint">Optional declared bounds to preserve.</param>
        /// <exception cref="DsdfFormatException">The graph cannot be exported.</exception>
        public static DsdfExportResult Export(NodeGraph graph, string? name = null,
            IReadOnlyList<DsdfMaterial>? materialsHint = null, DsdfBounds? boundsHint = null)
        {
            ArgumentNullException.ThrowIfNull(graph);
            List<string> warnings = [];

            GeometryOutputNode[] outputs = [.. graph.Nodes.OfType<GeometryOutputNode>()];
            if (outputs.Length == 0)
                throw new DsdfFormatException(
                    "Add a Geometry Output node and connect the final shape to it before exporting.");
            if (outputs.Length > 1)
                warnings.Add($"The graph has {outputs.Length} Geometry Output nodes; using the first one.");

            GeometryOutputNode output = outputs[0];
            NodeConnection? rootConnection = graph.GetInputConnection(output.Inputs[0]) ?? throw new DsdfFormatException("The Geometry Output node has no shape connected.");
            if (rootConnection.Output.Node is not IDsdfGeometryNode)
                throw new DsdfFormatException("The Geometry Output node must be fed by a geometry operator.");

            HashSet<Node> reachable = CollectReachableGeometryNodes(graph, rootConnection.Output.Node);
            IReadOnlyList<Node> ordered = graph.GetTopologicalOrder(out IReadOnlyList<Node> cyclicNodes);
            HashSet<Node> cyclic = [.. cyclicNodes];
            List<Node> geometryOrder = [.. ordered.Where(node => reachable.Contains(node))];
            foreach (Node node in cyclic.Where(reachable.Contains))
                throw new DsdfFormatException($"The geometry graph contains a cycle through '{node.Name}'.");

            DsdfDocument document = new();
            document.Metadata.Name = string.IsNullOrWhiteSpace(name) ? graph.Name : name;
            document.Metadata.Generator = "Division Engine Geometry Editor";
            document.Bounds = boundsHint;

            Dictionary<Node, int> emitted = [];
            Dictionary<Node, DsdfControl> controlsByNode = [];
            List<(int Index, DsdfSetMaterialNode Node)> materialNodes = [];
            int bakedNodes;

            foreach (Node node in geometryOrder)
            {
                if (node is not IDsdfGeometryNode geometry)
                    throw new DsdfFormatException($"'{node.Name}' is not a geometry operator.");
                if (node is DsdfSetMaterialNode materialNode)
                    materialNodes.Add((emitted.Count, materialNode));

                int documentIndex = document.Nodes.Count;
                List<(GeometryParameterNode Control, int Slot)> nodeTargets = [];
                Dictionary<NodePort, int> scalarSlots = [];
                // Material nodes carry their material index as an editor property rather
                // than a port, so their parameter port list is intentionally empty.
                int parameterPortCount = Math.Min(geometry.ParameterPorts.Count,
                    geometry.Operator.ParameterGroups.Length);
                for (int i = 0; i < parameterPortCount; i++)
                {
                    DsdfParamGroupInfo group = geometry.Operator.ParameterGroups[i];
                    if (group.Kind == DsdfParamKind.Float && group.ParameterIndices.Length == 1)
                        scalarSlots[geometry.ParameterPorts[i]] = group.ParameterIndices[0];
                }

                float[] parameters = geometry.CollectParameters(port =>
                {
                    NodeConnection? connection = graph.GetInputConnection(port);
                    if (connection is null)
                        return port.DefaultValue;
                    if (connection.Output.Node is GeometryParameterNode control &&
                        scalarSlots.TryGetValue(port, out int slot))
                    {
                        nodeTargets.Add((control, slot));
                        return control.DefaultValue;
                    }

                    if (!graph.TryEvaluateOutput(connection.Output, out object? value, out string? error))
                        throw new DsdfFormatException(
                            $"Could not evaluate the value feeding '{node.Name}.{port.Name}': {error}");
                    return NodeValueCoercion.Coerce(value, port.DataType);
                });

                List<int> inputs = [];
                foreach (NodePort shapePort in geometry.ShapeInputPorts)
                {
                    IReadOnlyList<NodeConnection> links = graph.GetInputConnections(shapePort);
                    if (links.Count == 0)
                        throw new DsdfFormatException(
                            $"{geometry.Operator.Title} node '{node.Name}' has an unconnected '{shapePort.Name}' input.");
                    foreach (NodeConnection link in links)
                    {
                        if (!emitted.TryGetValue(link.Output.Node, out int inputIndex))
                            throw new DsdfFormatException(
                                $"'{node.Name}.{shapePort.Name}' is fed by a node that cannot be exported.");
                        inputs.Add(inputIndex);
                    }
                }

                int index = document.Emit(geometry.ExportOpcode, parameters, [.. inputs]);
                emitted[node] = index;
                if (index != documentIndex) throw new InvalidOperationException("Emitted node index drifted.");

                foreach ((GeometryParameterNode control, int slot) in nodeTargets)
                {
                    if (!controlsByNode.TryGetValue(control, out DsdfControl? dsdfControl))
                    {
                        dsdfControl = new DsdfControl(control.Name, control.DefaultValue,
                            control.Minimum, control.Maximum);
                        controlsByNode[control] = dsdfControl;
                    }
                    dsdfControl.Targets.Add(new DsdfControlTarget(index, slot));
                }
            }

            document.Root = emitted.TryGetValue(rootConnection.Output.Node, out int rootIndex)
                ? rootIndex
                : throw new DsdfFormatException("The geometry output is not fed by an exported operator.");

            // Unreachable operators are legal editor content but are not part of the asset.
            int unreachableGeometry = graph.Nodes.Count(node => node is IDsdfGeometryNode && !reachable.Contains(node));
            if (unreachableGeometry > 0)
                warnings.Add($"{unreachableGeometry} geometry node(s) are not connected to the output and were not exported.");
            bakedNodes = CountBakedNodes(graph, reachable);
            if (bakedNodes > 0)
                warnings.Add($"{bakedNodes} numeric node(s) were evaluated and baked into constants.");

            foreach (DsdfControl control in controlsByNode.Values)
                document.Controls.Add(control);
            foreach (GeometryParameterNode controlNode in graph.Nodes.OfType<GeometryParameterNode>())
            {
                if (!controlsByNode.ContainsKey(controlNode))
                    warnings.Add($"Control '{controlNode.Name}' is not connected to an exported parameter.");
            }

            BuildMaterials(document, materialNodes, materialsHint, warnings);

            DsdfValidationResult validation = DsdfValidator.Check(document);
            if (!validation.IsValid)
                throw new DsdfFormatException(
                    "The graph produced an invalid DSDF document: " + string.Join(" ", validation.Errors));
            warnings.AddRange(validation.Warnings);
            if (warnings.Count > 0)
                warnings.Add("Exported with warnings; see the status line for details.");
            return new DsdfExportResult(document, warnings, bakedNodes);
        }

        private static HashSet<Node> CollectReachableGeometryNodes(NodeGraph graph, Node root)
        {
            HashSet<Node> reachable = [];
            Stack<Node> pending = new();
            pending.Push(root);
            while (pending.Count > 0)
            {
                Node node = pending.Pop();
                if (!reachable.Add(node)) continue;
                if (node is IDsdfGeometryNode geometry)
                {
                    foreach (NodePort port in geometry.ShapeInputPorts)
                    {
                        foreach (NodeConnection connection in graph.GetInputConnections(port))
                            pending.Push(connection.Output.Node);
                    }
                }
            }
            return reachable;
        }

        private static int CountBakedNodes(NodeGraph graph, HashSet<Node> reachable)
        {
            HashSet<Node> visited = [];
            Stack<Node> pending = new();
            int count = 0;
            foreach (Node node in reachable)
            {
                if (node is not IDsdfGeometryNode geometry) continue;
                foreach (NodePort port in geometry.ParameterPorts)
                {
                    NodeConnection? connection = graph.GetInputConnection(port);
                    if (connection is not null) pending.Push(connection.Output.Node);
                }
            }

            while (pending.Count > 0)
            {
                Node node = pending.Pop();
                if (!visited.Add(node)) continue;
                // Control nodes are exported as controls, not baked constants.
                if (node is GeometryParameterNode) continue;
                count++;
                foreach (NodePort input in node.Inputs)
                {
                    foreach (NodeConnection connection in graph.GetInputConnections(input))
                    {
                        Node upstream = connection.Output.Node;
                        if (!visited.Contains(upstream)) pending.Push(upstream);
                    }
                }
            }
            return count;
        }

        private static void BuildMaterials(DsdfDocument document,
            List<(int Index, DsdfSetMaterialNode Node)> materialNodes,
            IReadOnlyList<DsdfMaterial>? materialsHint, List<string> warnings)
        {
            if (materialsHint is not null)
            {
                foreach (DsdfMaterial material in materialsHint)
                    document.Materials.Add(CloneMaterial(material));
            }

            HashSet<int> writtenSlots = [];
            foreach ((_, DsdfSetMaterialNode node) in materialNodes)
            {
                int materialIndex = Math.Max(0, node.MaterialIndex);
                while (document.Materials.Count <= materialIndex)
                {
                    document.Materials.Add(new DsdfMaterial
                    {
                        Name = $"Material {document.Materials.Count}",
                    });
                }
                if (materialIndex != node.MaterialIndex)
                    warnings.Add($"'{node.Name}' has a negative material index and was written as 0.");

                DsdfMaterial target = document.Materials[materialIndex];
                bool differs = target.BaseColor.x != node.BaseColor.x ||
                               target.BaseColor.y != node.BaseColor.y ||
                               target.BaseColor.z != node.BaseColor.z ||
                               target.BaseColor.w != node.BaseColor.w ||
                               target.Metallic != node.Metallic ||
                               target.Roughness != node.Roughness ||
                               target.Emission.x != node.Emission.x ||
                               target.Emission.y != node.Emission.y ||
                               target.Emission.z != node.Emission.z ||
                               target.Emission.w != node.Emission.w ||
                               target.Specular != node.Specular ||
                               target.Ior != node.Ior ||
                               target.Transmission != node.Transmission ||
                               target.AbsorptionColor.x != node.AbsorptionColor.x ||
                               target.AbsorptionColor.y != node.AbsorptionColor.y ||
                               target.AbsorptionColor.z != node.AbsorptionColor.z ||
                               target.AbsorptionColor.w != node.AbsorptionColor.w ||
                               target.AbsorptionDistance != node.AbsorptionDistance ||
                               target.EmissionStrength != node.EmissionStrength ||
                               target.NormalStrength != node.NormalStrength ||
                               target.Occlusion != node.Occlusion;
                if (!writtenSlots.Add(materialIndex) && differs)
                {
                    warnings.Add($"Material slot {materialIndex} is written by more than one node with " +
                                 $"different values; '{node.Name}' wins.");
                }
                target.BaseColor = node.BaseColor;
                target.Metallic = node.Metallic;
                target.Roughness = node.Roughness;
                target.Emission = node.Emission;
                target.Specular = node.Specular;
                target.Ior = node.Ior;
                target.Transmission = node.Transmission;
                target.AbsorptionColor = node.AbsorptionColor;
                target.AbsorptionDistance = node.AbsorptionDistance;
                target.EmissionStrength = node.EmissionStrength;
                target.NormalStrength = node.NormalStrength;
                target.Occlusion = node.Occlusion;
                if (string.IsNullOrWhiteSpace(target.Name) || target.Name.StartsWith("Material ",
                        StringComparison.Ordinal))
                    target.Name = $"Material {materialIndex}";
            }

            if (document.Materials.Count > DsdfLimits.MaxMaterials)
                throw new DsdfFormatException(
                    $"The graph uses {document.Materials.Count} material slots, above the " +
                    $"{DsdfLimits.MaxMaterials} limit.");
        }

        private static DsdfMaterial CloneMaterial(DsdfMaterial material) => new()
        {
            Name = material.Name,
            BaseColor = material.BaseColor,
            Metallic = material.Metallic,
            Roughness = material.Roughness,
            Emission = material.Emission,
            Specular = material.Specular,
            Ior = material.Ior,
            Transmission = material.Transmission,
            AbsorptionColor = material.AbsorptionColor,
            AbsorptionDistance = material.AbsorptionDistance,
            EmissionStrength = material.EmissionStrength,
            NormalStrength = material.NormalStrength,
            Occlusion = material.Occlusion,
        };

        private static void Layout(NodeGraph graph, Node[] created, GeometryOutputNode output)
        {
            // Simple layered layout: column by input depth, rows within a column.
            int count = created.Length;
            int[] depth = new int[count];
            for (int i = 0; i < count; i++)
            {
                int nodeDepth = 0;
                if (created[i] is IDsdfGeometryNode geometry)
                {
                    foreach (NodePort port in geometry.ShapeInputPorts)
                    {
                        foreach (NodeConnection connection in graph.GetInputConnections(port))
                        {
                            int sourceIndex = Array.IndexOf(created, connection.Output.Node);
                            if (sourceIndex >= 0) nodeDepth = Math.Max(nodeDepth, depth[sourceIndex] + 1);
                        }
                    }
                }
                depth[i] = nodeDepth;
            }

            Dictionary<int, int> rows = [];
            int maxDepth = 0;
            for (int i = 0; i < count; i++)
            {
                rows.TryGetValue(depth[i], out int row);
                rows[depth[i]] = row + 1;
                created[i].X = 80 + depth[i] * 300;
                created[i].Y = 80 + row * 170;
                maxDepth = Math.Max(maxDepth, depth[i]);
            }

            output.X = 80 + (maxDepth + 1) * 300;
            output.Y = 200;

            int controlRow = 0;
            foreach (GeometryParameterNode control in graph.Nodes.OfType<GeometryParameterNode>())
            {
                control.X = -220;
                control.Y = 80 + controlRow * 120;
                controlRow++;
            }
        }

        private static string UniqueName(NodeGraph graph, string requested)
        {
            if (!graph.Nodes.Any(node => string.Equals(node.Name, requested, StringComparison.OrdinalIgnoreCase)))
                return requested;
            int suffix = 2;
            while (graph.Nodes.Any(node =>
                       string.Equals(node.Name, $"{requested} {suffix}", StringComparison.OrdinalIgnoreCase)))
                suffix++;
            return $"{requested} {suffix}";
        }
    }
}
