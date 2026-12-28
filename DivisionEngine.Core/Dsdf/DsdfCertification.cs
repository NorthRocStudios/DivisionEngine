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
    /// Conservative classification of a flattened DSDF program for the scene renderer.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A few scene-renderer fast paths are only sound for an exact signed distance field:
    /// the auxiliary shadow/AO bounding-volume culls, CTSS cone silhouette reconstruction
    /// and the normal-direction self-AO probes. Those paths treat the field like an
    /// ordinary exact primitive (1-Lipschitz and equal to the Euclidean distance to the
    /// surface).
    /// </para>
    /// <para>
    /// A flattened program is certified only when it is a hard union of exact primitive
    /// leaves under isometric transforms (translate, rotate, mirror). The hard minimum of
    /// exact signed distances is the exact signed distance to the union of the leaf sets;
    /// an isometry preserves distances (a mirror is the abs() fold, which is also an
    /// isometry). Smooth CSG, subtraction/intersection, non-uniform scale, repetition,
    /// twist/round/shell, displacement and fractals all produce conservative estimators
    /// rather than exact distances, so they stay uncertified and keep the old paths.
    /// </para>
    /// <para>
    /// The second flag, <see cref="BoundsVerifiedFlag"/>, says the document's optional
    /// declared AABB is *proven* to enclose the analytic union of the leaf bounds. The
    /// spec treats declared bounds as advisory (a reader only checks that they are
    /// finite and ordered), so the auxiliary bounds culls require this proof; the
    /// pre-existing per-ray candidate mask keeps trusting the declared bounds as before.
    /// </para>
    /// </remarks>
    public static class DsdfCertification
    {
        /// <summary>
        /// Bit value stored in <c>SDFObjectDTO.parameters.x</c> for a certified program.
        /// The scene shader mirrors this literal as <c>DSDF_FLAG_EXACT_UNION</c>.
        /// </summary>
        public const int ExactUnionFlag = 1;

        /// <summary>
        /// Bit value stored in <c>SDFObjectDTO.parameters.x</c> when the declared document
        /// bounds are proven to contain the analytic union of the leaf bounds. The scene
        /// shader mirrors this literal as <c>DSDF_FLAG_BOUNDS_VERIFIED</c>.
        /// </summary>
        public const int BoundsVerifiedFlag = 2;

        /// <summary>
        /// Bit value stored in <c>SDFObjectDTO.parameters.x</c> when a conservative DSDF
        /// field is safe to evaluate with the calibrated 5-probe self-AO SDF estimator
        /// (see <see cref="IsSelfAoProbeSafe"/>). This is a much weaker claim than
        /// <see cref="ExactUnionFlag"/>: the field may underestimate distance (smooth
        /// unions, subtraction, radial repetition), and only its magnitude near the
        /// surface was quality-tested for the AO probe. The bit never licenses cone
        /// tests, bounds culls or fixed-epsilon normals.
        /// </summary>
        public const int SelfAoProbeFlag = 4;

        /// <summary>
        /// Bit value stored in <c>SDFObjectDTO.parameters.x</c> when the CPU built a
        /// conservative object-level sub-bounds grid derived from a graph support set for
        /// an uncertified program. This is
        /// purely a visibility-culling aid: it does not assert exact distances, does not
        /// enable the verified-bounds auxiliary culls, and does not create leaf masks.
        /// The sub-bounds data lives separately and is consumed only by the per-ray
        /// candidate mask (see <see cref="DsdfSubBoundsBuilder"/>).
        /// </summary>
        public const int SubBoundsFlag = 8;

        /// <summary>
        /// Largest smoothing radius (k) a smooth CSG node may have for the self-AO probe
        /// whitelist. The polynomial smin/smax error is at most k/4, so 0.05 keeps the
        /// field's magnitude close to a distance without letting arbitrary blobs through.
        /// </summary>
        private const float MaxSelfAoProbeSmoothing = 0.05f;

        /// <summary>
        /// Returns the exactness classification of a flattened program:
        /// <see cref="ExactUnionFlag"/> when it is a hard union of exact primitives
        /// with isometric domain chains, otherwise 0.
        /// </summary>
        public static int Classify(DsdfPreviewProgram program)
        {
            ArgumentNullException.ThrowIfNull(program);
            DsdfPreviewNode[] nodes = program.Nodes;
            if (nodes.Length == 0) return 0;

            for (int i = 0; i < nodes.Length; i++)
            {
                DsdfPreviewNode node = nodes[i];
                int op = node.Op;
                if (IsExactLeaf(op))
                {
                    if (!HasValidLeafParameters(op, node.Parameters)) return 0;
                    if (!HasIsometricChain(program, node)) return 0;
                }
                else if (op is not (0x0201 or 0x0601))
                {
                    // Smooth union, intersection, subtraction, any unary modifier, any
                    // repetition or fractal: not an exact signed distance.
                    return 0;
                }
            }

            return ExactUnionFlag;
        }

        /// <summary>
        /// True when a conservative DSDF program may use the calibrated 5-probe SDF
        /// self-AO estimator instead of the 6×8 ray march. The whitelist is narrow: exact
        /// primitive leaves with valid parameters, hard/smooth CSG (smooth k ≤ 0.05),
        /// isometric transforms, radial repetition and set_material. Noise, twist, scale,
        /// other repetitions, unary modifiers and fractals are rejected. This is a quality
        /// heuristic for one estimator only; it does not certify the field as exact.
        /// </summary>
        public static bool IsSelfAoProbeSafe(DsdfPreviewProgram program)
        {
            ArgumentNullException.ThrowIfNull(program);
            DsdfPreviewNode[] nodes = program.Nodes;
            if (nodes.Length == 0) return false;

            for (int i = 0; i < nodes.Length; i++)
            {
                DsdfPreviewNode node = nodes[i];
                int op = node.Op;
                if (IsExactLeaf(op))
                {
                    if (!HasValidLeafParameters(op, node.Parameters)) return false;
                    if (!HasSelfAoProbeSafeChain(program, node)) return false;
                }
                else if (op == 0x0601)
                {
                    // Material paint only; leaves the distance stack unchanged.
                }
                else if (op is 0x0201 or 0x0202 or 0x0203 or 0x0204 or 0x0205 or 0x0206)
                {
                    if (op is 0x0202 or 0x0204 or 0x0206)
                    {
                        float k = node.Parameters.x;
                        if (!float.IsFinite(k) || k < 0f || k > MaxSelfAoProbeSmoothing) return false;
                    }
                }
                else
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Domain chains allowed for a self-AO-probe-safe program: translate, unit-quaternion
        /// rotate, mirror and radial repetition (count 1..64, radius ≥ 0, finite). Uniform
        /// scale, twist, elongate, cartesian repetition and unary modifiers are rejected.
        /// </summary>
        private static bool HasSelfAoProbeSafeChain(DsdfPreviewProgram program, DsdfPreviewNode node)
        {
            if (node.ChainCount <= 0) return true;
            if (node.ChainStart < 0 || node.ChainStart + node.ChainCount > program.ChainOps.Length)
                return false;
            for (int i = 0; i < node.ChainCount; i++)
            {
                DsdfPreviewChainOp op = program.ChainOps[node.ChainStart + i];
                if (op.Op == 0x0402)
                {
                    float count = op.Parameters.x;
                    float radius = op.Parameters.y;
                    if (!float.IsFinite(count) || !float.IsFinite(radius)) return false;
                    if (count < 1f || count > 64f || radius < 0f) return false;
                    continue;
                }
                if (op.Op is not (0x0101 or 0x0102 or 0x0105)) return false;
                if (op.Op == 0x0102)
                {
                    float n2 = op.Parameters.x * op.Parameters.x +
                               op.Parameters.y * op.Parameters.y +
                               op.Parameters.z * op.Parameters.z +
                               op.Parameters.w * op.Parameters.w;
                    if (MathF.Abs(n2 - 1f) > 1e-3f) return false;
                }
            }
            return true;
        }

        /// <summary>
        /// The primitive opcodes whose shader formula is an exact signed distance (sphere,
        /// box, rounded box, torus, cylinder, capsule). Cone is a documented 0.7071-scaled
        /// conservative approximation; ellipsoid is approximate; plane is unbounded;
        /// pyramid/hex prism/link are exact per the opcode table but are left out of this
        /// first whitelist pending their own pin tests; fractals do not qualify at all.
        /// </summary>
        public static bool IsExactLeaf(int op) =>
            op is 0x0001 or 0x0002 or 0x0003 or 0x0004 or 0x0005 or 0x0006;

        /// <summary>
        /// Checks the parameter domain in which the exact primitive formula stays an exact
        /// signed distance: non-negative extents, rounded-box bevel no larger than its
        /// smallest half extent, torus tube no larger than its ring radius.
        /// </summary>
        private static bool HasValidLeafParameters(int op, float4 p)
        {
            const float tol = 1e-5f;
            switch (op)
            {
                case 0x0001:
                    return p.x >= 0f && float.IsFinite(p.x);
                case 0x0002:
                    return p.x >= 0f && p.y >= 0f && p.z >= 0f;
                case 0x0003:
                    return p.x >= 0f && p.y >= 0f && p.z >= 0f &&
                           p.w >= -tol && p.w <= MathF.Min(p.x, MathF.Min(p.y, p.z)) + tol;
                case 0x0004:
                    return p.x >= 0f && p.y >= 0f && p.y <= p.x + tol;
                case 0x0005:
                case 0x0006:
                    return p.x >= 0f && p.y >= 0f;
                default:
                    return false;
            }
        }

        /// <summary>
        /// True when every domain transform between the root and this leaf is an isometry:
        /// translate (0x0101), rotate (0x0102) or mirror (0x0105). Uniform scale, twist,
        /// elongate and repetition change distances, so they are rejected. Rotations must
        /// be unit quaternions; a scaled quaternion would silently change distances.
        /// </summary>
        private static bool HasIsometricChain(DsdfPreviewProgram program, DsdfPreviewNode node)
        {
            if (node.ChainCount <= 0) return true;
            if (node.ChainStart < 0 || node.ChainStart + node.ChainCount > program.ChainOps.Length)
                return false;
            for (int i = 0; i < node.ChainCount; i++)
            {
                DsdfPreviewChainOp op = program.ChainOps[node.ChainStart + i];
                if (op.Op is not (0x0101 or 0x0102 or 0x0105)) return false;
                if (op.Op == 0x0102)
                {
                    float n2 = op.Parameters.x * op.Parameters.x +
                               op.Parameters.y * op.Parameters.y +
                               op.Parameters.z * op.Parameters.z +
                               op.Parameters.w * op.Parameters.w;
                    if (MathF.Abs(n2 - 1f) > 1e-3f) return false;
                }
            }
            return true;
        }

        /// <summary>
        /// True when the document's declared local AABB (with a small numeric tolerance)
        /// contains the union of the analytic leaf AABB lobes. The spec only treats
        /// declared bounds as an advisory hint, so the aux bounds culls require this proof.
        /// </summary>
        public static bool BoundsContainLeafUnion(DsdfBounds? declared, DsdfLeafBound[] leafBounds)
        {
            if (declared is null || !declared.IsFinite || !declared.IsOrdered || leafBounds.Length == 0)
                return false;

            float loX = float.MaxValue, loY = float.MaxValue, loZ = float.MaxValue;
            float hiX = float.MinValue, hiY = float.MinValue, hiZ = float.MinValue;
            foreach (DsdfLeafBound b in leafBounds)
            {
                loX = MathF.Min(loX, MathF.Min(b.Min.x, b.Max.x));
                loY = MathF.Min(loY, MathF.Min(b.Min.y, b.Max.y));
                loZ = MathF.Min(loZ, MathF.Min(b.Min.z, b.Max.z));
                hiX = MathF.Max(hiX, MathF.Max(b.Min.x, b.Max.x));
                hiY = MathF.Max(hiY, MathF.Max(b.Min.y, b.Max.y));
                hiZ = MathF.Max(hiZ, MathF.Max(b.Min.z, b.Max.z));
            }

            float sx = declared.Max.x - declared.Min.x;
            float sy = declared.Max.y - declared.Min.y;
            float sz = declared.Max.z - declared.Min.z;
            float tol = 1e-3f + 1e-4f * MathF.Max(sx, MathF.Max(sy, sz));
            return declared.Min.x <= loX + tol && declared.Min.y <= loY + tol &&
                   declared.Min.z <= loZ + tol &&
                   declared.Max.x >= hiX - tol && declared.Max.y >= hiY - tol &&
                   declared.Max.z >= hiZ - tol;
        }
    }
}
