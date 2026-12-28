//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.MathUtilities;
using DivisionEngine.Rendering;

namespace DivisionEngine.Dsdf
{
    /// <summary>
    /// Builds a conservative object-local uniform grid of sub-bounds for an uncertified
    /// DSDF program from a graph-derived support set. Unlike <see cref="DsdfLeafBoundsBuilder"/>,
    /// this never claims exact distances, hard-union leaf semantics, or a per-leaf mask.
    /// The support set is derived from the actual binary CSG tree and the exact-primitive
    /// leaf AABBs; the grid then partitions the support envelope. A ray that misses every
    /// cell cannot reach the root field's solid { f &lt;= 0 } or its surface.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Support algebra (r = level of { f_v &lt;= r }, root r = 0): exact leaf 0x0001..0x0006
    /// support is its local AABB expanded by r; translate/rotate/mirror/repeat_radial map
    /// that support back through the domain chain (repeat_radial enumerates all count radial
    /// copies, mirror branches lobes, rotate uses the inverse quaternion); hard union is the
    /// union of operand supports at r; smooth union passes r + k/4 to both operands (the
    /// polynomial smin differs from min by at most k/4); hard and smooth subtraction keep
    /// only the left operand's support (smax/max never leave its left operand's solid);
    /// hard and smooth intersection intersects the two operand supports at r (smax/max can
    /// only shrink the solid). set_material is distance-transparent. The root support is
    /// the union of the resulting AABBs; the grid is a 2x2x2 partition of its envelope plus
    /// a contained rounding pad. Every lobe is retained at this prototype stage: the cells
    /// are a conservative spatial partition, not a claim that each cell is occupied.
    /// </para>
    /// <para>
    /// Only exact primitive leaves, hard/smooth union/intersection/subtraction, set_material
    /// and translate/rotate/mirror/repeat_radial chains are supported. Scale, twist,
    /// elongate, cartesian repetition, noise/displacement, unary round/shell/onion/slice,
    /// non-exact primitives, fractals, over-budget lobe counts and missing declared bounds
    /// are not needed because support is derived from the graph; unsupported operations
    /// return false so the caller keeps the old object-level path. Declared bounds are not
    /// trusted as a containment proof and never shrink the support.
    /// </para>
    /// </remarks>
    public static class DsdfSubBoundsBuilder
    {
        /// <summary>Cells per local axis. 2 gives eight equally sized sub-bounds.</summary>
        public const int GridDivisions = 2;

        /// <summary>Maximum cells a single instance can carry.</summary>
        public const int MaxCellsPerInstance = GridDivisions * GridDivisions * GridDivisions;

        /// <summary>Maximum intermediate support lobes before falling back to the old path.</summary>
        public const int MaxSupportLobes = 128;

        private readonly struct SupportBox
        {
            public SupportBox(float3 min, float3 max) { Min = min; Max = max; }
            public float3 Min { get; }
            public float3 Max { get; }
        }

        private struct Expr
        {
            public int Op;
            public int Left;
            public int Right;
            public int NodeIndex;
            public float Smoothing;
        }

        /// <summary>
        /// Attempts to derive a support envelope and split it into a conservative object-local
        /// grid. Returns false for certified programs, unsupported operations, empty support
        /// or over-budget lobe counts; callers must then keep the existing object-level path.
        /// </summary>
        public static bool TryBuild(DsdfPreviewProgram program, out DsdfLeafBound[] bounds, out int cellCount)
        {
            ArgumentNullException.ThrowIfNull(program);
            bounds = [];
            cellCount = 0;
            if ((DsdfCertification.Classify(program) & DsdfCertification.ExactUnionFlag) != 0) return false;

            if (!TryBuildExpressionTree(program, out Expr[] expr, out int root)) return false;
            if (!TrySupport(program, expr, root, 0f, out List<SupportBox> lobes) || lobes.Count == 0) return false;

            float3 lo = new(float.MaxValue, float.MaxValue, float.MaxValue);
            float3 hi = new(float.MinValue, float.MinValue, float.MinValue);
            foreach (SupportBox lobe in lobes)
            {
                if (!IsFinite(lobe.Min) || !IsFinite(lobe.Max)) return false;
                lo = new float3(MathF.Min(lo.x, lobe.Min.x), MathF.Min(lo.y, lobe.Min.y), MathF.Min(lo.z, lobe.Min.z));
                hi = new float3(MathF.Max(hi.x, lobe.Max.x), MathF.Max(hi.y, lobe.Max.y), MathF.Max(hi.z, lobe.Max.z));
            }

            float sx = hi.x - lo.x, sy = hi.y - lo.y, sz = hi.z - lo.z;
            float diag = MathF.Sqrt(sx * sx + sy * sy + sz * sz);
            if (!(diag > 1e-6f) || !float.IsFinite(diag)) return false;
            float tol = 1e-3f + 1e-4f * diag;
            lo -= new float3(tol, tol, tol);
            hi += new float3(tol, tol, tol);
            if (!IsFinite(lo) || !IsFinite(hi)) return false;

            List<DsdfLeafBound> cells = new(MaxCellsPerInstance);
            int ordinal = 0;
            for (int z = 0; z < GridDivisions; z++)
            {
                for (int y = 0; y < GridDivisions; y++)
                {
                    for (int x = 0; x < GridDivisions; x++)
                    {
                        float x0 = lo.x + (hi.x - lo.x) * (x / (float)GridDivisions);
                        float x1 = lo.x + (hi.x - lo.x) * ((x + 1) / (float)GridDivisions);
                        float y0 = lo.y + (hi.y - lo.y) * (y / (float)GridDivisions);
                        float y1 = lo.y + (hi.y - lo.y) * ((y + 1) / (float)GridDivisions);
                        float z0 = lo.z + (hi.z - lo.z) * (z / (float)GridDivisions);
                        float z1 = lo.z + (hi.z - lo.z) * ((z + 1) / (float)GridDivisions);
                        cells.Add(new DsdfLeafBound
                        {
                            Min = new float4(x0, y0, z0, 0f),
                            Max = new float4(x1, y1, z1, 0f),
                            LeafIndex = ordinal++,
                        });
                    }
                }
            }

            bounds = [.. cells];
            cellCount = ordinal;
            return true;
        }

        private static bool TryBuildExpressionTree(DsdfPreviewProgram program, out Expr[] expr, out int root)
        {
            DsdfPreviewNode[] nodes = program.Nodes;
            expr = new Expr[nodes.Length];
            int[] stack = new int[nodes.Length];
            int sp = 0;
            for (int i = 0; i < nodes.Length; i++)
            {
                DsdfPreviewNode node = nodes[i];
                int op = node.Op;
                if (DsdfCertification.IsExactLeaf(op))
                {
                    expr[i] = new Expr { Op = op, Left = -1, Right = -1, NodeIndex = i };
                    stack[sp++] = i;
                }
                else if (op == 0x0601)
                {
                    if (sp < 1) { root = -1; return false; }
                    expr[i] = new Expr { Op = op, Left = stack[--sp], Right = -1, NodeIndex = i };
                    stack[sp++] = i;
                }
                else if (op is >= 0x0201 and <= 0x0206)
                {
                    if (sp < 2) { root = -1; return false; }
                    int b = stack[--sp];
                    int a = stack[--sp];
                    expr[i] = new Expr
                    {
                        Op = op, Left = a, Right = b, NodeIndex = i,
                        Smoothing = node.Parameters.x,
                    };
                    stack[sp++] = i;
                }
                else
                {
                    root = -1;
                    return false;
                }
            }
            if (sp != 1) { root = -1; return false; }
            root = stack[0];
            return true;
        }

        private static bool TrySupport(DsdfPreviewProgram program, Expr[] expr, int index, float r,
            out List<SupportBox> boxes)
        {
            boxes = [];
            Expr e = expr[index];
            int op = e.Op;
            if (DsdfCertification.IsExactLeaf(op))
                return TryLeafSupport(program, program.Nodes[e.NodeIndex], r, out boxes);
            if (op == 0x0601)
                return TrySupport(program, expr, e.Left, r, out boxes);
            if (op == 0x0201 || op == 0x0202)
            {
                float childR = r;
                if (op == 0x0202)
                {
                    float k = e.Smoothing;
                    if (!float.IsFinite(k)) return false;
                    childR = r + MathF.Max(k, 0f) * 0.25f;
                    if (!float.IsFinite(childR)) return false;
                }
                if (!TrySupport(program, expr, e.Left, childR, out List<SupportBox> left)) return false;
                if (!TrySupport(program, expr, e.Right, childR, out List<SupportBox> right)) return false;
                if (left.Count + right.Count > MaxSupportLobes) return false;
                boxes.AddRange(left);
                boxes.AddRange(right);
                return true;
            }
            if (op == 0x0203 || op == 0x0204)
            {
                // max(a, -b) and smax(a, -b, k) are both >= a, so { f <= r } is contained
                // in the left operand's { a <= r }; dropping the cutter adds no solid.
                return TrySupport(program, expr, e.Left, r, out boxes);
            }
            if (op == 0x0205 || op == 0x0206)
            {
                // max(a, b) and smax(a, b, k) are both >= max(a, b), so { f <= r } is
                // contained in both operands' level-r supports.
                if (!TrySupport(program, expr, e.Left, r, out List<SupportBox> left)) return false;
                if (!TrySupport(program, expr, e.Right, r, out List<SupportBox> right)) return false;
                foreach (SupportBox a in left)
                {
                    foreach (SupportBox b in right)
                    {
                        SupportBox q = Intersect(a, b);
                        if (q.Min.x <= q.Max.x && q.Min.y <= q.Max.y && q.Min.z <= q.Max.z)
                        {
                            boxes.Add(q);
                            if (boxes.Count > MaxSupportLobes) return false;
                        }
                    }
                }
                return true;
            }
            return false;
        }

        private static bool TryLeafSupport(DsdfPreviewProgram program, DsdfPreviewNode node, float r,
            out List<SupportBox> boxes)
        {
            boxes = [];
            if (!TryPrimitiveAabb(node.Op, node.Parameters, out float3 lo, out float3 hi)) return false;
            float e = MathF.Max(r, 0f);
            if (!float.IsFinite(e)) return false;
            List<SupportBox> lobes = [new SupportBox(lo - new float3(e, e, e), hi + new float3(e, e, e))];

            for (int c = node.ChainCount - 1; c >= 0; c--)
            {
                if (node.ChainStart < 0 || node.ChainStart + node.ChainCount > program.ChainOps.Length) return false;
                DsdfPreviewChainOp chainOp = program.ChainOps[node.ChainStart + c];
                if (!AllFinite(chainOp.Parameters)) return false;
                int op = chainOp.Op;
                if (op == 0x0101)
                {
                    float3 t = new(chainOp.Parameters.x, chainOp.Parameters.y, chainOp.Parameters.z);
                    for (int i = 0; i < lobes.Count; i++)
                        lobes[i] = new SupportBox(lobes[i].Min + t, lobes[i].Max + t);
                }
                else if (op == 0x0102)
                {
                    float4 inv = new(-chainOp.Parameters.x, -chainOp.Parameters.y,
                        -chainOp.Parameters.z, chainOp.Parameters.w);
                    float n2 = chainOp.Parameters.x * chainOp.Parameters.x +
                               chainOp.Parameters.y * chainOp.Parameters.y +
                               chainOp.Parameters.z * chainOp.Parameters.z +
                               chainOp.Parameters.w * chainOp.Parameters.w;
                    if (MathF.Abs(n2 - 1f) > 1e-3f) return false;
                    for (int i = 0; i < lobes.Count; i++)
                        lobes[i] = RotateBox(lobes[i], inv);
                }
                else if (op == 0x0105)
                {
                    float maskValue = chainOp.Parameters.x;
                    if (maskValue < 0f || maskValue > 7f || maskValue != MathF.Floor(maskValue)) return false;
                    int mask = (int)maskValue;
                    List<SupportBox> expanded = [];
                    foreach (SupportBox lobe in lobes)
                    {
                        List<SupportBox> variants = [lobe];
                        for (int axis = 0; axis < 3; axis++)
                        {
                            if ((mask & (1 << axis)) == 0) continue;
                            List<SupportBox> next = [];
                            foreach (SupportBox v in variants)
                            {
                                next.Add(v);
                                float3 a = v.Min, b = v.Max;
                                if (axis == 0) { a.x = -v.Max.x; b.x = -v.Min.x; }
                                else if (axis == 1) { a.y = -v.Max.y; b.y = -v.Min.y; }
                                else { a.z = -v.Max.z; b.z = -v.Min.z; }
                                next.Add(new SupportBox(a, b));
                            }
                            variants = next;
                        }
                        expanded.AddRange(variants);
                    }
                    lobes = expanded;
                }
                else if (op == 0x0402)
                {
                    float countValue = chainOp.Parameters.x;
                    float radius = chainOp.Parameters.y;
                    if (countValue < 1f || countValue > 64f || countValue != MathF.Floor(countValue) ||
                        radius < 0f || !float.IsFinite(radius)) return false;
                    int count = (int)countValue;
                    if (count > MaxSupportLobes / System.Math.Max(lobes.Count, 1)) return false;
                    float step = 2f * MathF.PI / count;
                    List<SupportBox> expanded = [];
                    foreach (SupportBox lobe in lobes)
                    {
                        for (int s = 0; s < count; s++)
                        {
                            float angle = s * step;
                            float ca = MathF.Cos(angle);
                            float sa = MathF.Sin(angle);
                            float3 mn = new(float.MaxValue, float.MaxValue, float.MaxValue);
                            float3 mx = new(float.MinValue, float.MinValue, float.MinValue);
                            for (int corner = 0; corner < 8; corner++)
                            {
                                float3 p = new(
                                    ((corner & 1) == 0 ? lobe.Min.x : lobe.Max.x) + radius,
                                    (corner & 2) == 0 ? lobe.Min.y : lobe.Max.y,
                                    (corner & 4) == 0 ? lobe.Min.z : lobe.Max.z);
                                // Any consistent rotation direction is fine: all count sectors
                                // are enumerated, so the union is the complete radial preimage.
                                float3 q = new(ca * p.x + sa * p.z, p.y, -sa * p.x + ca * p.z);
                                mn = new float3(MathF.Min(mn.x, q.x), MathF.Min(mn.y, q.y), MathF.Min(mn.z, q.z));
                                mx = new float3(MathF.Max(mx.x, q.x), MathF.Max(mx.y, q.y), MathF.Max(mx.z, q.z));
                            }
                            expanded.Add(new SupportBox(mn, mx));
                        }
                    }
                    lobes = expanded;
                    if (lobes.Count > MaxSupportLobes) return false;
                }
                else
                {
                    // Scale, twist, elongate, cartesian repeat, etc. change the support rule.
                    return false;
                }

                if (lobes.Count > MaxSupportLobes) return false;
                foreach (SupportBox lobe in lobes)
                    if (!IsFinite(lobe.Min) || !IsFinite(lobe.Max)) return false;
            }

            boxes = lobes;
            return boxes.Count > 0;
        }

        private static SupportBox RotateBox(SupportBox box, float4 inverseQuaternion)
        {
            float3 mn = new(float.MaxValue, float.MaxValue, float.MaxValue);
            float3 mx = new(float.MinValue, float.MinValue, float.MinValue);
            for (int corner = 0; corner < 8; corner++)
            {
                float3 p = new(
                    (corner & 1) == 0 ? box.Min.x : box.Max.x,
                    (corner & 2) == 0 ? box.Min.y : box.Max.y,
                    (corner & 4) == 0 ? box.Min.z : box.Max.z);
                float3 q = inverseQuaternion.RotateVector(p);
                mn = new float3(MathF.Min(mn.x, q.x), MathF.Min(mn.y, q.y), MathF.Min(mn.z, q.z));
                mx = new float3(MathF.Max(mx.x, q.x), MathF.Max(mx.y, q.y), MathF.Max(mx.z, q.z));
            }
            return new SupportBox(mn, mx);
        }

        private static SupportBox Intersect(SupportBox a, SupportBox b) => new(
            new float3(MathF.Max(a.Min.x, b.Min.x), MathF.Max(a.Min.y, b.Min.y), MathF.Max(a.Min.z, b.Min.z)),
            new float3(MathF.Min(a.Max.x, b.Max.x), MathF.Min(a.Max.y, b.Max.y), MathF.Min(a.Max.z, b.Max.z)));

        private static bool TryPrimitiveAabb(int op, float4 p, out float3 lo, out float3 hi)
        {
            lo = default;
            hi = default;
            if (!AllFinite(p)) return false;
            switch (op)
            {
                case 0x0001: // sphere
                {
                    if (p.x < 0f) return false;
                    float r = p.x;
                    lo = new float3(-r); hi = new float3(r);
                    return true;
                }
                case 0x0002: // box
                case 0x0003: // rounded box: outer half extents (bevel cuts inward)
                {
                    if (p.x < 0f || p.y < 0f || p.z < 0f) return false;
                    if (op == 0x0003 &&
                        (p.w < -1e-5f || p.w > MathF.Min(p.x, MathF.Min(p.y, p.z)) + 1e-5f))
                        return false;
                    lo = new float3(-p.x, -p.y, -p.z); hi = new float3(p.x, p.y, p.z);
                    return true;
                }
                case 0x0004: // torus: ring radius p.x, tube radius p.y, tube <= ring
                {
                    if (p.x < 0f || p.y < 0f || p.y > p.x + 1e-5f) return false;
                    float outer = p.x + p.y;
                    lo = new float3(-outer, -p.y, -outer); hi = new float3(outer, p.y, outer);
                    return true;
                }
                case 0x0005: // cylinder
                {
                    if (p.x < 0f || p.y < 0f) return false;
                    lo = new float3(-p.x, -p.y, -p.x); hi = new float3(p.x, p.y, p.x);
                    return true;
                }
                case 0x0006: // capsule
                {
                    if (p.x < 0f || p.y < 0f) return false;
                    lo = new float3(-p.x, -(p.y + p.x), -p.x); hi = new float3(p.x, p.y + p.x, p.x);
                    return true;
                }
                default:
                    return false;
            }
        }

        private static bool AllFinite(float4 p) =>
            float.IsFinite(p.x) && float.IsFinite(p.y) && float.IsFinite(p.z) && float.IsFinite(p.w);

        private static bool IsFinite(float3 p) =>
            float.IsFinite(p.x) && float.IsFinite(p.y) && float.IsFinite(p.z);
    }
}
