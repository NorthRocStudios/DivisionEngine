//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Rendering;

namespace DivisionEngine.Dsdf
{
    /// <summary>
    /// Flattened, GPU-friendly form of a DSDF document for the compute-shader preview.
    /// The graph is expanded to a postfix stack-machine program: each point-dependent
    /// instruction carries the domain-transform chain from the root to its own local
    /// space, so the shader can evaluate any transform/repetition composition without
    /// recursion.
    /// </summary>
    public sealed class DsdfPreviewProgram
    {
        private DsdfPreviewProgram(DsdfPreviewNode[] nodes, DsdfPreviewNode[] distanceNodes,
            DsdfPreviewChainOp[] chainOps, DsdfPreviewMaterial[] materials, int maxStackDepth,
            int expansion)
        {
            Nodes = nodes;
            DistanceNodes = distanceNodes;
            ChainOps = chainOps;
            Materials = materials;
            MaxStackDepth = maxStackDepth;
            ExpandedNodeCount = expansion;
        }

        /// <summary>Maximum instruction count the GPU program can hold.</summary>
        public const int MaxInstructions = 4096;

        /// <summary>Maximum stack depth the HLSL shader supports.</summary>
        public const int MaxStackDepthLimit = 48;

        /// <summary>Maximum node visits allowed during expansion.</summary>
        public const int MaxExpansion = 16_384;

        /// <summary>Maximum combined chain-op count.</summary>
        public const int MaxChainOps = 4096;

        /// <summary>Expanded postfix instructions.</summary>
        public DsdfPreviewNode[] Nodes { get; }

        /// <summary>
        /// Material-free postfix stream: <see cref="Nodes"/> with every set_material
        /// (0x0601) instruction removed. set_material only paints a material slot and
        /// leaves the distance stack untouched, so this stream evaluates to exactly the
        /// same distance as the full program without the material bookkeeping. The index
        /// of a leaf (for the per-ray leaf mask) is unchanged because set_material is
        /// never a leaf.
        /// </summary>
        public DsdfPreviewNode[] DistanceNodes { get; }

        /// <summary>Domain-transform chains referenced by point-dependent instructions.</summary>
        public DsdfPreviewChainOp[] ChainOps { get; }

        /// <summary>Material table copied from the document.</summary>
        public DsdfPreviewMaterial[] Materials { get; }

        /// <summary>Deepest local stack the program needs.</summary>
        public int MaxStackDepth { get; }

        /// <summary>How many document nodes were visited during expansion.</summary>
        public int ExpandedNodeCount { get; }

        /// <summary>
        /// Attempts to flatten a document into the GPU preview representation.
        /// </summary>
        /// <param name="document">Validated DSDF document.</param>
        /// <param name="program">Program when the document can be represented.</param>
        /// <param name="reason">Why the document cannot be represented.</param>
        /// <returns>True when a GPU program was built.</returns>
        public static bool TryBuild(DsdfDocument document, out DsdfPreviewProgram? program, out string? reason)
        {
            program = null;
            reason = null;
            ArgumentNullException.ThrowIfNull(document);
            if (document.Nodes.Count == 0 || document.Root < 0)
            {
                reason = "The document has no root.";
                return false;
            }

            Builder builder = new(document);
            List<ChainEntry> chain = [];
            int stackDepth = 0;
            if (!builder.EmitNode(document.Root, chain, depth: 0, ref stackDepth))
            {
                reason = builder.Error ?? "The document could not be flattened.";
                return false;
            }
            if (stackDepth != 1)
            {
                reason = "The flattened program does not leave exactly one value.";
                return false;
            }
            if (builder.MaxStackDepth > MaxStackDepthLimit)
            {
                reason = $"The flattened program needs stack depth {builder.MaxStackDepth}, " +
                         $"above the GPU preview limit of {MaxStackDepthLimit}.";
                return false;
            }

            List<DsdfPreviewNode> distanceNodes = new(builder.Nodes.Count);
            foreach (DsdfPreviewNode node in builder.Nodes)
                if (node.Op != 0x0601) distanceNodes.Add(node);
            program = new DsdfPreviewProgram([.. builder.Nodes], [.. distanceNodes],
                [.. builder.ChainOps], builder.Materials, builder.MaxStackDepth, builder.Expansion);
            return true;
        }

        private readonly record struct ChainEntry(int Op, float4 Parameters);

        private sealed class Builder
        {
            private readonly DsdfDocument document;
            private readonly List<DsdfPreviewNode> nodes = [];
            private readonly List<DsdfPreviewChainOp> chainOps = [];
            private int expansion;
            private int maxStackDepth;

            public Builder(DsdfDocument document)
            {
                this.document = document;
                Materials = new DsdfPreviewMaterial[document.Materials.Count];
                for (int i = 0; i < document.Materials.Count; i++)
                {
                    DsdfMaterial material = document.Materials[i];
                    Materials[i] = new DsdfPreviewMaterial
                    {
                        BaseColor = material.BaseColor,
                        Emission = material.Emission,
                        EmissionStrength = material.EmissionStrength,
                        Metallic = material.Metallic,
                        Roughness = material.Roughness,
                    };
                }
            }

            public string? Error { get; private set; }

            public int MaxStackDepth => maxStackDepth;

            public IReadOnlyList<DsdfPreviewNode> Nodes => nodes;

            public IReadOnlyList<DsdfPreviewChainOp> ChainOps => chainOps;

            public DsdfPreviewMaterial[] Materials { get; }

            public int Expansion => expansion;

            public bool EmitNode(int index, List<ChainEntry> chain, int depth, ref int stackDepth)
            {
                if (Error is not null) return false;
                if (depth > 128)
                {
                    Error = "The graph is deeper than the GPU preview supports.";
                    return false;
                }
                if (++expansion > MaxExpansion)
                {
                    Error = "The graph is too large for the lightweight GPU preview.";
                    return false;
                }
                if (nodes.Count >= MaxInstructions)
                {
                    Error = "The graph expands to too many preview instructions.";
                    return false;
                }
                if (index < 0 || index >= document.Nodes.Count)
                {
                    Error = "The graph references a node outside the document.";
                    return false;
                }

                DsdfNode node = document.Nodes[index];
                int op = (int)node.Opcode;
                bool known = DsdfOperators.TryGet(node.Opcode, out _);

                if (!known)
                {
                    // Unknown opcodes degrade to a conservative union of their inputs,
                    // matching the CPU evaluator.
                    return EmitUnionList(node.Inputs, chain, depth, ref stackDepth,
                        smooth: false, smoothing: 0f);
                }

                if (IsDomainOp(op))
                {
                    chain.Add(new ChainEntry(op, ToParameters(node.Parameters)));
                    if (!EmitNode(node.Inputs[0], chain, depth + 1, ref stackDepth)) return false;
                    chain.RemoveAt(chain.Count - 1);
                    return true;
                }

                if (IsLeaf(op))
                {
                    int chainStart = chain.Count > 0 ? chainOps.Count : -1;
                    foreach (ChainEntry entry in chain)
                    {
                        if (chainOps.Count >= MaxChainOps)
                        {
                            Error = "The graph has too many domain transforms for the GPU preview.";
                            return false;
                        }
                        chainOps.Add(new DsdfPreviewChainOp
                        {
                            Parameters = entry.Parameters,
                            Op = entry.Op,
                        });
                    }
                    nodes.Add(new DsdfPreviewNode
                    {
                        Parameters = ToParameters(node.Parameters),
                        Op = op,
                        Material = -1,
                        ChainStart = chainStart,
                        ChainCount = chainStart < 0 ? 0 : chain.Count,
                    });
                    stackDepth++;
                    maxStackDepth = Math.Max(maxStackDepth, stackDepth);
                    return true;
                }

                if (op is 0x0201 or 0x0202 or 0x0203 or 0x0204 or 0x0205 or 0x0206)
                {
                    if (!EmitNode(node.Inputs[0], chain, depth + 1, ref stackDepth)) return false;
                    if (!EmitNode(node.Inputs[1], chain, depth + 1, ref stackDepth)) return false;
                    AddCombine(op, node.Parameters);
                    stackDepth--;
                    return true;
                }

                if (op is 0x0207 or 0x0208)
                {
                    if (!EmitUnionList(node.Inputs, chain, depth, ref stackDepth,
                            smooth: op == 0x0208,
                            smoothing: node.Parameters.Length > 0 ? node.Parameters[0] : 0f))
                        return false;
                    return true;
                }

                // 0x0307 (slice) tests the plane in its own local space, so it carries the
                // same domain-transform chain as a leaf. 0x0303 (noise) needs it as well.
                if (op is 0x0301 or 0x0302 or 0x0303 or 0x0306 or 0x0307)
                {
                    if (!EmitNode(node.Inputs[0], chain, depth + 1, ref stackDepth)) return false;
                    int chainStart = -1;
                    int chainCount = 0;
                    if (op is 0x0303 or 0x0307 && chain.Count > 0)
                    {
                        chainStart = chainOps.Count;
                        foreach (ChainEntry entry in chain)
                        {
                            chainOps.Add(new DsdfPreviewChainOp
                            {
                                Parameters = entry.Parameters,
                                Op = entry.Op,
                            });
                        }
                        chainCount = chain.Count;
                    }
                    nodes.Add(new DsdfPreviewNode
                    {
                        Parameters = ToParameters(node.Parameters),
                        Op = op,
                        Material = -1,
                        ChainStart = chainStart,
                        ChainCount = chainCount,
                    });
                    return true;
                }

                if (op == 0x0601)
                {
                    if (!EmitNode(node.Inputs[0], chain, depth + 1, ref stackDepth)) return false;
                    int materialIndex = node.Parameters.Length > 0 ? (int)node.Parameters[0] : 0;
                    nodes.Add(new DsdfPreviewNode
                    {
                        Parameters = new float4(materialIndex, 0f, 0f, 0f),
                        Op = op,
                        Material = materialIndex,
                        ChainStart = -1,
                    });
                    return true;
                }

                Error = $"Opcode 0x{op:X4} is not supported by the lightweight GPU preview.";
                return false;
            }

            private bool EmitUnionList(int[] inputs, List<ChainEntry> chain, int depth,
                ref int stackDepth, bool smooth, float smoothing)
            {
                if (inputs.Length == 0)
                {
                    Error = "An unknown or union-list node has no inputs.";
                    return false;
                }

                if (!EmitNode(inputs[0], chain, depth + 1, ref stackDepth)) return false;
                for (int i = 1; i < inputs.Length; i++)
                {
                    if (!EmitNode(inputs[i], chain, depth + 1, ref stackDepth)) return false;
                    AddCombine(smooth ? 0x0202 : 0x0201, [smoothing]);
                    stackDepth--;
                }
                return true;
            }

            private void AddCombine(int op, float[] parameters)
            {
                nodes.Add(new DsdfPreviewNode
                {
                    Parameters = op is 0x0202 or 0x0204 or 0x0206
                        ? ToParameters(parameters)
                        : new float4(0f, 0f, 0f, 0f),
                    Op = op,
                    Material = -1,
                    ChainStart = -1,
                });
            }

            private static bool IsDomainOp(int op) => op
                is 0x0101 or 0x0102 or 0x0103 or 0x0105
                or 0x0304 or 0x0305
                or 0x0401 or 0x0402;

            private static bool IsLeaf(int op) =>
                op is >= 0x0001 and <= 0x000C ||
                op is >= 0x0501 and <= 0x0503;

            private static float4 ToParameters(float[] parameters) => new(
                parameters.Length > 0 ? parameters[0] : 0f,
                parameters.Length > 1 ? parameters[1] : 0f,
                parameters.Length > 2 ? parameters[2] : 0f,
                parameters.Length > 3 ? parameters[3] : 0f);
        }
    }
}
