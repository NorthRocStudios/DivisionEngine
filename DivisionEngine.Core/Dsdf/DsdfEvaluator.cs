//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
namespace DivisionEngine.Dsdf
{
    using DivisionEngine.Nodes.Sdf;
    /// <summary>One distance-field sample produced by <see cref="DsdfEvaluator"/>.</summary>
    /// <param name="Distance">Signed distance; negative inside.</param>
    /// <param name="Material">Index of the winning material, or -1 when none is bound.</param>
    public readonly record struct DsdfSample(float Distance, int Material);

    /// <summary>
    /// CPU evaluator for a DSDF document.
    /// </summary>
    /// <remarks>
    /// The graph is hash-consed before evaluation, as the format requires. Two nodes with
    /// identical <c>(opcode, params, inputs)</c> share one evaluation slot, so a
    /// legal-but-exponential DAG such as <c>union(a, a)</c> chained 18 deep stays linear
    /// in distinct nodes instead of in paths. That is a conformance requirement, not an
    /// optimisation: without it a 20-node file can stall a frame.
    ///
    /// Transforms and domain repetition evaluate their child at a different point, so
    /// evaluation is a memoised depth-first walk keyed by <c>(slot, point)</c> rather
    /// than one flat forward pass. The walk uses an explicit stack: a hostile but legal
    /// file cannot overflow the CLR stack. The evaluator is safe to call from several
    /// threads; every thread gets its own memo and stack.
    /// </remarks>
    public sealed class DsdfEvaluator
    {
        // Absolute guard rails for hostile-but-legal documents. The safe evaluator is
        // iterative, but a shared subgraph reached through distinct domain transforms can
        // still create exponentially many (slot, point) evaluations.
        private const int MaxFastShapeDepth = 256;
        private const int MaxEvaluationVisitFloor = 16_384;
        private const int MaxEvaluationVisitCeiling = 1_000_000;
        private const int EvaluationVisitsPerNode = 32;

        private readonly DsdfDocument document;
        private readonly int[] nodeToSlot;
        private readonly uint[] slotOpcodes;
        private readonly float[][] slotParams;
        private readonly int[][] slotInputSlots;
        private readonly int[] slotMaterialIndex;
        private readonly int rootSlot;
        private readonly int graphDepth;
        private readonly int evaluationVisitLimit;
        private readonly ThreadLocal<EvaluationState> state = new(() => new EvaluationState());

        /// <summary>
        /// Compiles a document into an evaluation plan.
        /// </summary>
        /// <param name="document">Document to evaluate.</param>
        /// <exception cref="DsdfFormatException">The document is invalid.</exception>
        public DsdfEvaluator(DsdfDocument document)
        {
            this.document = document ?? throw new ArgumentNullException(nameof(document));
            DsdfValidator.Validate(document);

            nodeToSlot = new int[document.Nodes.Count];
            List<uint> opcodes = [];
            List<float[]> parameters = [];
            List<int[]> inputSlots = [];
            List<int> materials = [];
            Dictionary<CanonicalKey, int> canonical = [];

            for (int i = 0; i < document.Nodes.Count; i++)
            {
                DsdfNode node = document.Nodes[i];
                bool known = DsdfOperators.TryGet(node.Opcode, out _);
                // Unknown opcodes degrade to a conservative union of their inputs
                // (SPEC §3.2) and share the union's evaluation semantics.
                uint opcode = known ? node.Opcode : DsdfOpcode.UnionList;
                float[] prm = known ? node.Parameters : [];
                int[] inputs = new int[node.Inputs.Length];
                for (int j = 0; j < node.Inputs.Length; j++)
                    inputs[j] = nodeToSlot[node.Inputs[j]];

                CanonicalKey key = new(opcode, prm, inputs);
                if (canonical.TryGetValue(key, out int existing))
                {
                    nodeToSlot[i] = existing;
                    continue;
                }

                int slot = opcodes.Count;
                canonical.Add(key, slot);
                opcodes.Add(opcode);
                parameters.Add(prm);
                inputSlots.Add(inputs);
                materials.Add(opcode == DsdfOpcode.SetMaterial ? (int)prm[0] : -1);
                nodeToSlot[i] = slot;
            }

            slotOpcodes = [.. opcodes];
            slotParams = [.. parameters];
            slotInputSlots = [.. inputSlots];
            slotMaterialIndex = [.. materials];
            rootSlot = document.Root >= 0 ? nodeToSlot[document.Root] : -1;
            graphDepth = ComputeGraphDepth();
            evaluationVisitLimit = Math.Clamp(
                slotOpcodes.Length * EvaluationVisitsPerNode,
                MaxEvaluationVisitFloor,
                MaxEvaluationVisitCeiling);
        }

        /// <summary>The document this evaluator was built from.</summary>
        public DsdfDocument Document => document;

        /// <summary>Number of distinct evaluation slots after hash-consing.</summary>
        public int DistinctNodeCount => slotOpcodes.Length;

        /// <summary>Number of nodes in the source document.</summary>
        public int NodeCount => document.Nodes.Count;

        /// <summary>Depth of the graph after hash-consing.</summary>
        public int GraphDepth => graphDepth;

        /// <summary>Evaluates the root field at a point.</summary>
        /// <param name="point">World-space point.</param>
        /// <returns>Signed distance; negative inside.</returns>
        public float Evaluate(float3 point) => EvaluateSample(point).Distance;

        /// <summary>
        /// Compiles the document into a shape-closure tree for interactive previews.
        /// </summary>
        /// <remarks>
        /// The safe evaluator memoises every <c>(slot, point)</c> pair with a dictionary,
        /// which is correct but far too slow for tens of thousands of raymarch samples.
        /// This method builds an <see cref="SdfShape"/> closure tree from the same
        /// hash-consed plan. It is only offered when the tree expansion stays bounded, so
        /// an adversarial diamond DAG falls back to the safe evaluator instead of
        /// exploding exponentially. Material indices are preserved; preview colours come
        /// from the document material table.
        /// </remarks>
        /// <param name="shape">Compiled shape when successful.</param>
        /// <param name="maxExpansion">Maximum expanded node visits allowed per sample.</param>
        /// <returns>True when the graph is small enough for the fast preview path.</returns>
        public bool TryCreateFastShape(out SdfShape? shape, int maxExpansion = 200_000)
        {
            shape = null;
            if (rootSlot < 0 || slotOpcodes.Length > 16_384 || graphDepth > MaxFastShapeDepth) return false;

            // Expansion counts how many node visits a single sample costs before CSE.
            long[] expansion = new long[slotOpcodes.Length];
            for (int slot = 0; slot < slotOpcodes.Length; slot++)
            {
                long total = 1;
                foreach (int input in slotInputSlots[slot])
                {
                    total += expansion[input];
                    if (total > maxExpansion) break;
                }
                expansion[slot] = Math.Min(total, maxExpansion + 1L);
            }
            if (expansion[rootSlot] > maxExpansion) return false;

            SdfShape[] shapes = new SdfShape[slotOpcodes.Length];
            float4 fallbackColor = new(0.72f, 0.74f, 0.78f, 1f);
            for (int slot = 0; slot < slotOpcodes.Length; slot++)
            {
                uint opcode = slotOpcodes[slot];
                float[] parameters = slotParams[slot];
                int[] inputSlots = slotInputSlots[slot];
                SdfShape[] children = new SdfShape[inputSlots.Length];
                for (int i = 0; i < inputSlots.Length; i++) children[i] = shapes[inputSlots[i]];

                float4 color = fallbackColor;
                int materialIndex = slotMaterialIndex[slot];
                if (materialIndex >= 0 && materialIndex < document.Materials.Count)
                    color = document.Materials[materialIndex].BaseColor;

                string description = DsdfOperators.Describe(opcode);
                shapes[slot] = new SdfShape(point => DsdfShapeOps.Evaluate(opcode, point, parameters,
                    children, color), color, description);
            }

            shape = shapes[rootSlot];
            return true;
        }

        /// <summary>
        /// Evaluates the root field, returning both distance and material.
        /// </summary>
        /// <param name="point">World-space point.</param>
        public DsdfSample EvaluateSample(float3 point)
        {
            if (rootSlot < 0) throw new DsdfFormatException("The document has no root node.");
            EvaluationState eval = state.Value!;
            eval.Memo.Clear();
            eval.Frames.Clear();
            eval.Visits = 0;
            eval.Frames.Add(new Frame(rootSlot, point, isExit: false));

            while (eval.Frames.Count > 0)
            {
                if (++eval.Visits > evaluationVisitLimit)
                    throw new DsdfFormatException(
                        $"DSDF evaluation exceeded the host complexity limit ({evaluationVisitLimit} visits).");

                int last = eval.Frames.Count - 1;
                Frame frame = eval.Frames[last];
                eval.Frames.RemoveAt(last);

                MemoKey key = new(frame.Slot, frame.Point);
                if (!frame.IsExit)
                {
                    if (eval.Memo.ContainsKey(key)) continue;

                    uint opcode = slotOpcodes[frame.Slot];
                    int[] inputs = slotInputSlots[frame.Slot];
                    if (IsLeaf(opcode))
                    {
                        eval.Memo[key] = new DsdfSample(
                            DsdfShapeOps.LeafDistance(opcode, frame.Point, slotParams[frame.Slot]), -1);
                        continue;
                    }

                    // Schedule this frame's completion, then its children so they are
                    // evaluated first. LIFO: push exit first, children after.
                    eval.Frames.Add(new Frame(frame.Slot, frame.Point, isExit: true));
                    PushChildren(eval, opcode, frame.Point, slotParams[frame.Slot], inputs);
                    continue;
                }

                if (eval.Memo.ContainsKey(key)) continue;
                eval.Memo[key] = Combine(opcode: slotOpcodes[frame.Slot], frame.Point,
                    slotParams[frame.Slot], slotMaterialIndex[frame.Slot], inputs:
                    slotInputSlots[frame.Slot], eval);
            }

            return eval.Memo[new MemoKey(rootSlot, point)];
        }

        private static bool IsLeaf(uint opcode) =>
            opcode is >= DsdfOpcode.Sphere and <= DsdfOpcode.Link ||
            opcode is >= DsdfOpcode.Mandelbulb and <= DsdfOpcode.Mandelbox;

        private static void PushChildren(EvaluationState eval, uint opcode, float3 point,
            float[] prm, int[] inputs)
        {
            if (DsdfShapeOps.TransformsChildPoint(opcode))
            {
                float3 childPoint = DsdfShapeOps.TransformPoint(opcode, point, prm);
                eval.Frames.Add(new Frame(inputs[0], childPoint, isExit: false));
                return;
            }

            for (int i = 0; i < inputs.Length; i++)
                eval.Frames.Add(new Frame(inputs[i], point, isExit: false));
        }

        private static DsdfSample Combine(uint opcode, float3 point, float[] prm, int materialIndex,
            int[] inputs, EvaluationState eval)
        {
            switch (opcode)
            {
                case var _ when DsdfShapeOps.TransformsChildPoint(opcode):
                {
                    DsdfSample child = eval.Memo[new MemoKey(inputs[0],
                        DsdfShapeOps.TransformPoint(opcode, point, prm))];
                    return child with
                    {
                        Distance = child.Distance * DsdfShapeOps.TransformDistanceScale(opcode, prm),
                    };
                }
                case DsdfOpcode.Union:
                case DsdfOpcode.SmoothUnion:
                {
                    DsdfSample a = eval.Memo[new MemoKey(inputs[0], point)];
                    DsdfSample b = eval.Memo[new MemoKey(inputs[1], point)];
                    bool aWins = a.Distance <= b.Distance;
                    float distance = opcode == DsdfOpcode.Union
                        ? MathF.Min(a.Distance, b.Distance)
                        : DsdfShapeOps.Smin(a.Distance, b.Distance, prm[0]);
                    return new DsdfSample(distance, aWins ? a.Material : b.Material);
                }
                case DsdfOpcode.Subtract:
                case DsdfOpcode.SmoothSubtract:
                case DsdfOpcode.Intersect:
                case DsdfOpcode.SmoothIntersect:
                {
                    DsdfSample a = eval.Memo[new MemoKey(inputs[0], point)];
                    DsdfSample b = eval.Memo[new MemoKey(inputs[1], point)];
                    float distance = opcode switch
                    {
                        DsdfOpcode.Subtract => MathF.Max(a.Distance, -b.Distance),
                        DsdfOpcode.SmoothSubtract => DsdfShapeOps.Smax(a.Distance, -b.Distance, prm[0]),
                        DsdfOpcode.Intersect => MathF.Max(a.Distance, b.Distance),
                        _ => DsdfShapeOps.Smax(a.Distance, b.Distance, prm[0]),
                    };
                    // SPEC section 5.4: an intersection inherits the material of the
                    // operand that wins the max (ties keep A, matching the scene shader).
                    // Smooth intersection stays on A: the reference material pass does
                    // that, and the scene shader still needs a matching decision.
                    int material = opcode == DsdfOpcode.Intersect && b.Distance > a.Distance
                        ? b.Material
                        : a.Material;
                    return new DsdfSample(distance, material);
                }
                case DsdfOpcode.UnionList:
                case DsdfOpcode.SmoothUnionList:
                {
                    DsdfSample first = eval.Memo[new MemoKey(inputs[0], point)];
                    float distance = first.Distance;
                    int material = first.Material;
                    float bestDistance = first.Distance;
                    for (int i = 1; i < inputs.Length; i++)
                    {
                        DsdfSample candidate = eval.Memo[new MemoKey(inputs[i], point)];
                        if (candidate.Distance < bestDistance)
                        {
                            bestDistance = candidate.Distance;
                            material = candidate.Material;
                        }
                        if (opcode == DsdfOpcode.SmoothUnionList)
                            distance = DsdfShapeOps.Smin(distance, candidate.Distance, prm[0]);
                        else
                            distance = MathF.Min(distance, candidate.Distance);
                    }
                    return new DsdfSample(distance, material);
                }
                case DsdfOpcode.Round:
                {
                    DsdfSample child = eval.Memo[new MemoKey(inputs[0], point)];
                    return child with { Distance = child.Distance - prm[0] };
                }
                case DsdfOpcode.Shell:
                {
                    DsdfSample child = eval.Memo[new MemoKey(inputs[0], point)];
                    return child with { Distance = MathF.Abs(child.Distance) - prm[0] };
                }
                case DsdfOpcode.Onion:
                {
                    DsdfSample child = eval.Memo[new MemoKey(inputs[0], point)];
                    return child with
                    {
                        Distance = DsdfShapeOps.OnionDistance(child.Distance, prm[0], prm[1], prm[2]),
                    };
                }
                case DsdfOpcode.Slice:
                {
                    DsdfSample child = eval.Memo[new MemoKey(inputs[0], point)];
                    return child with
                    {
                        Distance = DsdfShapeOps.SliceDistance(child.Distance, point, prm),
                    };
                }
                case DsdfOpcode.DisplaceNoise:
                {
                    DsdfSample child = eval.Memo[new MemoKey(inputs[0], point)];
                    float noise = DsdfShapeOps.Noise3(
                        point.x * prm[1], point.y * prm[1], point.z * prm[1], (int)prm[3]);
                    return child with { Distance = child.Distance + prm[0] * noise };
                }
                case DsdfOpcode.SetMaterial:
                {
                    DsdfSample child = eval.Memo[new MemoKey(inputs[0], point)];
                    return child with { Material = materialIndex };
                }
                default:
                {
                    DsdfSample best = eval.Memo[new MemoKey(inputs[0], point)];
                    for (int i = 1; i < inputs.Length; i++)
                    {
                        DsdfSample candidate = eval.Memo[new MemoKey(inputs[i], point)];
                        if (candidate.Distance < best.Distance) best = candidate;
                    }
                    return best;
                }
            }
        }

        private int ComputeGraphDepth()
        {
            int[] depth = new int[slotOpcodes.Length];
            for (int slot = 0; slot < slotOpcodes.Length; slot++)
            {
                int nodeDepth = 0;
                foreach (int input in slotInputSlots[slot])
                    nodeDepth = Math.Max(nodeDepth, depth[input] + 1);
                depth[slot] = nodeDepth;
            }
            return slotOpcodes.Length == 0 ? 0 : depth[rootSlot];
        }

        private sealed class EvaluationState
        {
            public readonly Dictionary<MemoKey, DsdfSample> Memo = [];
            public readonly List<Frame> Frames = [];
            public int Visits;
        }

        private readonly struct Frame(int slot, float3 point, bool isExit)
        {
            public readonly int Slot = slot;
            public readonly float3 Point = point;
            public readonly bool IsExit = isExit;
        }

        private readonly struct MemoKey(int slot, float3 point) : IEquatable<MemoKey>
        {
            private readonly int slot = slot;
            private readonly float x = point.x;
            private readonly float y = point.y;
            private readonly float z = point.z;

            public bool Equals(MemoKey other) =>
                slot == other.slot && x.Equals(other.x) && y.Equals(other.y) && z.Equals(other.z);

            public override bool Equals(object? obj) => obj is MemoKey other && Equals(other);

            public override int GetHashCode()
            {
                HashCode hash = new();
                hash.Add(slot);
                hash.Add(x);
                hash.Add(y);
                hash.Add(z);
                return hash.ToHashCode();
            }
        }

        private readonly struct CanonicalKey(uint opcode, float[] parameters, int[] inputs) : IEquatable<CanonicalKey>
        {
            private readonly uint opcode = opcode;
            private readonly float[] parameters = parameters;
            private readonly int[] inputs = inputs;

            public bool Equals(CanonicalKey other)
            {
                if (opcode != other.opcode) return false;
                if (parameters.Length != other.parameters.Length) return false;
                for (int i = 0; i < parameters.Length; i++)
                    if (!parameters[i].Equals(other.parameters[i])) return false;
                return inputs.AsSpan().SequenceEqual(other.inputs);
            }

            public override bool Equals(object? obj) => obj is CanonicalKey other && Equals(other);

            public override int GetHashCode()
            {
                HashCode hash = new();
                hash.Add(opcode);
                foreach (float value in parameters) hash.Add(value);
                foreach (int input in inputs) hash.Add(input);
                return hash.ToHashCode();
            }
        }
    }
}
