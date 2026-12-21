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
    /// Compiles a non-certified DSDF postfix program into the stage/operand table the scene
    /// shader's <c>DsdfSpineField</c> evaluates. The root smooth-union chain is kept in its
    /// exact left-operand order (one stage per smooth operand) while all-hard-union subtrees
    /// are flattened to a single min group (min is associative). Anything this builder does
    /// not understand returns false and the shader keeps using the distance-only interpreter.
    /// </summary>
    /// <remarks>
    /// <para>Table layout in the shared <c>dsdfUnionNodes</c> buffer (DsdfPreviewNode records):</para>
    /// <para>
    /// stage header  : Op = 0x0202, Parameters.x = smoothing k (0 for a hard-union stage),
    ///                 ChainCount = operand count, ChainStart = relative index of the first
    ///                 operand, Material = -1. The shader only reads ChainCount and
    ///                 Parameters.x.
    /// </para>
    /// <para>
    /// operand       : direct leaf  -> Op = leaf opcode, Parameters = leaf parameters,
    ///                 ChainStart/ChainCount = the leaf's preview chain, Material = leaf ordinal;
    ///                 residual     -> Op = -1, ChainStart/ChainCount = a span of the program's
    ///                 distance-only stream (dsdfDistanceOffset is added by DsdfScenePrograms).
    /// </para>
    /// <para>
    /// Smooth union is not associative, so the stage grouping is a correctness requirement:
    /// a flat per-operand smin fold is wrong for Warden (its last two smooth operands are
    /// themselves hard-union groups). Hard unions are only flattened inside a stage's min
    /// group, where reassociation is bit-exact.
    /// </para>
    /// </remarks>
    public static class DsdfSpineBuilder
    {
        private struct Expr
        {
            public int Op;
            public int Left;
            public int Right;
            public int Lo;
            public int Hi;
            public int LeafOrdinal;
        }

        /// <summary>
        /// Builds the stage/operand table for a flattened program. Returns false when the
        /// program is not a union/smooth-union root or contains an opcode the stage parser
        /// does not know; the caller then keeps the distance-only interpreter path.
        /// </summary>
        public static bool TryBuild(DsdfPreviewProgram program, out DsdfPreviewNode[] nodes,
            out int stageCount)
        {
            nodes = [];
            stageCount = 0;
            if (program is null) return false;
            DsdfPreviewNode[] src = program.Nodes;
            if (src.Length == 0) return false;

            Expr[] expr = new Expr[src.Length];
            int[] stack = new int[src.Length];
            int sp = 0;
            int leafOrdinal = 0;
            for (int i = 0; i < src.Length; i++)
            {
                int op = src[i].Op;
                if (IsLeaf(op))
                {
                    expr[i] = new Expr { Op = op, Left = -1, Right = -1, Lo = i, Hi = i,
                        LeafOrdinal = leafOrdinal++ };
                    stack[sp++] = i;
                }
                else if (op == 0x0601 || op is 0x0301 or 0x0302 or 0x0303 or 0x0306 or 0x0307)
                {
                    if (sp < 1) return false;
                    int child = stack[--sp];
                    expr[i] = new Expr { Op = op, Left = child, Right = -1, Lo = expr[child].Lo,
                        Hi = i, LeafOrdinal = -1 };
                    stack[sp++] = i;
                }
                else if (op is >= 0x0201 and <= 0x0206)
                {
                    if (sp < 2) return false;
                    int b = stack[--sp];
                    int a = stack[--sp];
                    expr[i] = new Expr { Op = op, Left = a, Right = b, Lo = expr[a].Lo,
                        Hi = i, LeafOrdinal = -1 };
                    stack[sp++] = i;
                }
                else
                {
                    return false;
                }
            }
            if (sp != 1) return false;
            int root = stack[0];
            if (expr[root].Op is not (0x0201 or 0x0202)) return false;

            // Distance-only node numbering: how many non-set_material nodes precede index i.
            int[] distPrefix = new int[src.Length + 1];
            for (int i = 0; i < src.Length; i++)
                distPrefix[i + 1] = distPrefix[i] + (src[i].Op != 0x0601 ? 1 : 0);

            List<DsdfPreviewNode> table = [];
            List<int> operands = [];
            bool ok = true;

            void FlattenMin(int e)
            {
                // Iterative in-order flattening of hard-union subtrees (left operand first).
                Stack<int> work = new();
                work.Push(e);
                while (work.Count > 0)
                {
                    int x = work.Pop();
                    if (expr[x].Op == 0x0201)
                    {
                        work.Push(expr[x].Right);
                        work.Push(expr[x].Left);
                    }
                    else
                    {
                        operands.Add(x);
                    }
                }
            }

            void EmitStage(int e, float k)
            {
                operands.Clear();
                FlattenMin(e);
                if (operands.Count == 0) { ok = false; return; }
                int header = table.Count;
                table.Add(new DsdfPreviewNode
                {
                    Op = 0x0202,
                    Parameters = new float4(k, 0f, 0f, 0f),
                    Material = -1,
                    ChainStart = header + 1,
                    ChainCount = operands.Count,
                });
                foreach (int o in operands)
                {
                    int leaf = UnwrapMaterial(expr, o);
                    if (IsLeaf(expr[leaf].Op))
                    {
                        DsdfPreviewNode ln = src[expr[leaf].Lo];
                        table.Add(new DsdfPreviewNode
                        {
                            Op = ln.Op,
                            Parameters = ln.Parameters,
                            Material = expr[leaf].LeafOrdinal,
                            ChainStart = ln.ChainStart,
                            ChainCount = ln.ChainCount,
                        });
                    }
                    else
                    {
                        int lo = expr[o].Lo;
                        int hi = expr[o].Hi;
                        int start = distPrefix[lo];
                        int count = distPrefix[hi + 1] - start;
                        if (count <= 0) { ok = false; return; }
                        table.Add(new DsdfPreviewNode
                        {
                            Op = -1,
                            Parameters = new float4(0f, 0f, 0f, 0f),
                            Material = -1,
                            ChainStart = start,
                            ChainCount = count,
                        });
                    }
                }
            }

            if (expr[root].Op == 0x0202)
            {
                List<int> chain = [];
                int cur = root;
                while (expr[cur].Op == 0x0202)
                {
                    chain.Add(cur);
                    cur = expr[cur].Left;
                }
                EmitStage(cur, 0f);
                for (int i = chain.Count - 1; i >= 0 && ok; i--)
                {
                    int c = chain[i];
                    EmitStage(expr[c].Right, src[c].Parameters.x);
                }
            }
            else
            {
                EmitStage(root, 0f);
            }

            if (!ok) return false;
            stageCount = CountStages(table);
            if (stageCount <= 0) return false;
            nodes = [.. table];
            return true;
        }

        private static int UnwrapMaterial(Expr[] expr, int e)
        {
            // set_material is distance-transparent; the operand's leaf/subtree is its child.
            int cur = e;
            while (expr[cur].Op == 0x0601 && expr[cur].Left >= 0) cur = expr[cur].Left;
            return cur;
        }

        private static int CountStages(List<DsdfPreviewNode> table)
        {
            int count = 0;
            int i = 0;
            while (i < table.Count)
            {
                if (table[i].Op != 0x0202) return -1;
                int n = table[i].ChainCount;
                if (n <= 0 || i + 1 + n > table.Count) return -1;
                count++;
                i += 1 + n;
            }
            return count;
        }

        private static bool IsLeaf(int op) =>
            (op >= 0x0001 && op <= 0x000C) || (op >= 0x0501 && op <= 0x0503);
    }
}
