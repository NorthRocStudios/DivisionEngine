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
    /// Builds conservative per-leaf AABB bounds for a certified exact-union DSDF program.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Bounds are computed analytically in the leaf's primitive-local frame and pushed
    /// back through the leaf's domain chain in reverse. Translate adds the translation,
    /// rotate applies the inverse quaternion to the eight corners, and mirror branches
    /// the bound into its reflected lobes (applying |x| to a bound's centre would be
    /// wrong when the centre lies on the mirrored side). The result is expressed in the
    /// DSDF instance's local space (the space <c>DsdfField</c> receives after the world
    /// -> local object transform).
    /// </para>
    /// <para>
    /// Only the exact leaf opcodes are supported; the classifier must already have
    /// certified the program (hard union, isometric chains).
    /// </para>
    /// </remarks>
    public static class DsdfLeafBoundsBuilder
    {
        /// <summary>Maximum number of DSDF instances the per-ray leaf mask words can hold.</summary>
        public const int MaxLeafMaskInstances = 4;

        /// <summary>Maximum leaves per instance for a 32-bit leaf-mask word.</summary>
        public const int MaxLeavesPerInstance = 32;

        /// <summary>
        /// Builds the primitive-local leaf AABB lobes for a certified exact-union program.
        /// Returns false when the program is not certified or uses an opcode whose bound
        /// the builder does not know.
        /// </summary>
        public static bool TryBuild(DsdfPreviewProgram program, out DsdfLeafBound[] bounds, out int leafCount)
        {
            ArgumentNullException.ThrowIfNull(program);
            bounds = [];
            leafCount = 0;
            if ((DsdfCertification.Classify(program) & DsdfCertification.ExactUnionFlag) == 0)
                return false;

            List<DsdfLeafBound> records = [];
            int ordinal = 0;
            for (int n = 0; n < program.Nodes.Length; n++)
            {
                DsdfPreviewNode node = program.Nodes[n];
                if (!DsdfCertification.IsExactLeaf(node.Op)) continue;
                if (!TryPrimitiveAabb(node.Op, node.Parameters, out float3 lo, out float3 hi)) return false;

                List<(float3 Lo, float3 Hi)> lobes = [(lo, hi)];
                for (int c = node.ChainCount - 1; c >= 0; c--)
                {
                    DsdfPreviewChainOp chainOp = program.ChainOps[node.ChainStart + c];
                    if (chainOp.Op == 0x0101)
                    {
                        float3 t = new(chainOp.Parameters.x, chainOp.Parameters.y, chainOp.Parameters.z);
                        for (int k = 0; k < lobes.Count; k++)
                            lobes[k] = (lobes[k].Lo + t, lobes[k].Hi + t);
                    }
                    else if (chainOp.Op == 0x0102)
                    {
                        float4 inv = new(-chainOp.Parameters.x, -chainOp.Parameters.y,
                            -chainOp.Parameters.z, chainOp.Parameters.w);
                        for (int k = 0; k < lobes.Count; k++)
                        {
                            (float3 a, float3 b) = lobes[k];
                            float3 mn = new(float.MaxValue);
                            float3 mx = new(float.MinValue);
                            for (int corner = 0; corner < 8; corner++)
                            {
                                float3 p = new(
                                    (corner & 1) == 0 ? a.x : b.x,
                                    (corner & 2) == 0 ? a.y : b.y,
                                    (corner & 4) == 0 ? a.z : b.z);
                                float3 r = inv.RotateVector(p);
                                mn = new float3(MathF.Min(mn.x, r.x), MathF.Min(mn.y, r.y), MathF.Min(mn.z, r.z));
                                mx = new float3(MathF.Max(mx.x, r.x), MathF.Max(mx.y, r.y), MathF.Max(mx.z, r.z));
                            }
                            lobes[k] = (mn, mx);
                        }
                    }
                    else if (chainOp.Op == 0x0105)
                    {
                        int mask = (int)chainOp.Parameters.x;
                        List<(float3 Lo, float3 Hi)> expanded = [];
                        foreach ((float3 a, float3 b) in lobes)
                        {
                            List<(float3 Lo, float3 Hi)> variants = [(a, b)];
                            for (int axis = 0; axis < 3; axis++)
                            {
                                if ((mask & (1 << axis)) == 0) continue;
                                List<(float3 Lo, float3 Hi)> next = [];
                                foreach ((float3 va, float3 vb) in variants)
                                {
                                    next.Add((va, vb));
                                    float3 ma = va, mb = vb;
                                    if (axis == 0) { ma.x = -vb.x; mb.x = -va.x; }
                                    else if (axis == 1) { ma.y = -vb.y; mb.y = -va.y; }
                                    else { ma.z = -vb.z; mb.z = -va.z; }
                                    next.Add((ma, mb));
                                }
                                variants = next;
                            }
                            expanded.AddRange(variants);
                        }
                        lobes = expanded;
                    }
                    else
                    {
                        // Certified programs only use translate/rotate/mirror; anything
                        // else means the classifier and this builder disagree.
                        return false;
                    }
                }

                foreach ((float3 a, float3 b) in lobes)
                {
                    records.Add(new DsdfLeafBound
                    {
                        Min = new float4(a.x, a.y, a.z, 0f),
                        Max = new float4(b.x, b.y, b.z, 0f),
                        LeafIndex = ordinal,
                    });
                }
                ordinal++;
                if (ordinal > MaxLeavesPerInstance) return false;
            }

            if (ordinal == 0) return false;
            bounds = [.. records];
            leafCount = ordinal;
            return true;
        }

        private static bool TryPrimitiveAabb(int op, float4 p, out float3 lo, out float3 hi)
        {
            switch (op)
            {
                case 0x0001: // sphere
                {
                    float r = MathF.Abs(p.x);
                    lo = new float3(-r); hi = new float3(r);
                    return true;
                }
                case 0x0002: // box
                case 0x0003: // rounded box: outer half extents are the parameters (the bevel cuts inward)
                {
                    float x = MathF.Abs(p.x), y = MathF.Abs(p.y), z = MathF.Abs(p.z);
                    lo = new float3(-x, -y, -z); hi = new float3(x, y, z);
                    return true;
                }
                case 0x0004: // torus
                {
                    float outer = MathF.Abs(p.x) + MathF.Abs(p.y);
                    float tube = MathF.Abs(p.y);
                    lo = new float3(-outer, -tube, -outer); hi = new float3(outer, tube, outer);
                    return true;
                }
                case 0x0005: // cylinder
                {
                    float r = MathF.Abs(p.x), h = MathF.Abs(p.y);
                    lo = new float3(-r, -h, -r); hi = new float3(r, h, r);
                    return true;
                }
                case 0x0006: // capsule
                {
                    float r = MathF.Abs(p.x), h = MathF.Abs(p.y);
                    lo = new float3(-r, -(h + r), -r); hi = new float3(r, h + r, r);
                    return true;
                }
                default:
                    lo = default; hi = default;
                    return false;
            }
        }
    }
}