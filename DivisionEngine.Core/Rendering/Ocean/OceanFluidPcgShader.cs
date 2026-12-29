//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// ============================================================================
// Ocean Fluid Stage-1 PCG pressure solver shaders.
// Host: RenderPipeline.OceanFluid.cs (binds every field by the names below).
// ============================================================================
//
// PRESSURE MATRIX
// ---------------
// Rows exist for all N^3 cells. For a fluid cell (cellType == 1) with
// diag = number of in-domain neighbours that are not solid (air counts;
// outside-domain neighbours are solid/Neumann):
//     A p = diag * p_c - sum over FLUID neighbours p_nb      (off-diagonal -1)
// If diag == 0 the cell is treated as air (identity row). Air/solid rows are
// identity. Identity rows have RHS 0 (Divergence writes 0 for them; Init also
// forces r = 0 there), so their pressure stays 0. p_air = 0 in the projection.
//
// SCALAR BUFFERS (float[4], host ping-pongs A/B after every PCG iteration)
// -------------------------------------------------------------------------
//   pcgScalarA[1] = current r.z
//   pcgScalarB[1] = new r.z
//   pcgScalarB[0] = d.q
//   pcgScalarB[2] = residual r.r (on demand, after FinalizeResidual)
//
// HOST ITERATION SEQUENCE (exact order used by RenderPipeline.OceanFluid.cs)
// ---------------------------------------------------------------------------
//   Init -> FinalizeRZInit                     (A[1] = B[1] = r.z; x = 0, r = rhs,
//                                               z = r/diag, d = z)
//   for iter in 0..iters-1:
//       ApplyA      -> FinalizeDQ              (B[0] = d.q; q = A*d)
//       UpdateXRZ                              (alpha = A[1]/max(B[0],1e-20);
//                                               x += alpha*d; r -= alpha*q; z = r/diag)
//                   -> FinalizeRZ              (B[1] = new r.z)
//       UpdateD                                (beta = max(B[1],0)/max(A[1],1e-20) clamped
//                                               to [0,2]; d = z + beta*d)
//       host swaps scalarA <-> scalarB
//   Residual -> FinalizeResidual               (B[2] = r.r)   [on demand]
//
// KERNELS / DISPATCH CONTRACT
// ---------------------------
// OceanFluidPcgShader: kernels Init, ApplyA, UpdateXRZ, UpdateD, Residual.
//   All are [Kernel(64, 1, 1)] and linear in id.x; host dispatches
//   pcgBlockCount = ceil(N^3 / 64) groups. Each block reduces one 64-lane value
//   through [GroupShared(64)] float[64] scratch with
//   Barriers.GroupMemoryBarrierWithGroupSync(); lane 0 writes
//   pcgPartial[blockIndex]. Init/ApplyA/UpdateXRZ/Residual write one partial
//   per block; UpdateD does not reduce (it leaves pcgPartial untouched, and is
//   dispatched with the same block count).
//   uniforms: int gridN; int pcgBlockCount
//   SRVs (t0..t3): rhs (StructuredBuffer<float>), cellType (StructuredBuffer<int>),
//                  pcgScalarA (StructuredBuffer<float>), pcgScalarB (StructuredBuffer<float>)
//   UAVs (u0..u5): pressure (RWStructuredBuffer<float>, = PCG x), pcgR, pcgZ,
//                  pcgQ, pcgD, pcgPartial (all RWStructuredBuffer<float>)
//   GroupShared: float[64] scratch
//
// OceanFluidPcgFinalizeShader: kernels FinalizeRZInit, FinalizeDQ, FinalizeRZ,
//   FinalizeResidual. All are [Kernel(64, 1, 1)]; host dispatches 1 group of 64
//   threads. Each lane sums a strided slice of pcgPartial[0..pcgBlockCount),
//   then the 64 lanes reduce through [GroupShared(64)] float[64] scratch with
//   Barriers.GroupMemoryBarrierWithGroupSync(); lane 0 writes the scalar(s):
//     FinalizeRZInit -> A[1] = B[1] = r.z
//     FinalizeDQ     -> B[0] = d.q
//     FinalizeRZ     -> B[1] = new r.z
//     FinalizeResidual -> B[2] = r.r
//   Non-finite or negative partial sums (rounding noise) are clamped to 0.
//   Residual lanes that overflow are clamped to 1e20 rather than dropped, so a
//   broken residual stays visible to the host instead of reading as zero.
//   uniform: int pcgBlockCount
//   SRV: t0 pcgPartial (StructuredBuffer<float>)
//   UAVs: u0 pcgScalarA, u1 pcgScalarB (RWStructuredBuffer<float>)
//   GroupShared: float[64] scratch
//
// Guards: alpha is clamped to [0, 1e6]; beta is clamped to [0, 2]; r, z, q, d,
// x and partial sums are checked for NaN/Inf (non-finite -> 0) before use.
//
using DivisionEngine.Graphics;
using DivisionEngine.MathLib;

namespace DivisionEngine.Rendering.Ocean
{
    /// <summary>
    /// Jacobi-preconditioned conjugate-gradient grids. Kernels: <c>Init</c>,
    /// <c>ApplyA</c>, <c>UpdateXRZ</c>, <c>UpdateD</c>, <c>Residual</c> (64x1x1,
    /// flat id.x over N^3 cells, <c>pcgBlockCount</c> groups). Uniforms:
    /// <c>gridN</c>, <c>pcgBlockCount</c>; SRVs: <c>rhs</c>, <c>cellType</c>,
    /// <c>pcgScalarA</c>, <c>pcgScalarB</c>; UAVs: <c>pressure</c> (x), <c>pcgR</c>,
    /// <c>pcgZ</c>, <c>pcgQ</c>, <c>pcgD</c>, <c>pcgPartial</c>.
    /// </summary>
    [Shader]
    public struct OceanFluidPcgShader
    {
        public int gridN;
        public int pcgBlockCount;

        [ShaderResource] public StructuredBuffer<float> rhs;
        [ShaderResource] public StructuredBuffer<int> cellType;
        [ShaderResource] public StructuredBuffer<float> pcgScalarA;
        [ShaderResource] public StructuredBuffer<float> pcgScalarB;
        [ShaderResource] public RWStructuredBuffer<float> pressure;
        [ShaderResource] public RWStructuredBuffer<float> pcgR;
        [ShaderResource] public RWStructuredBuffer<float> pcgZ;
        [ShaderResource] public RWStructuredBuffer<float> pcgQ;
        [ShaderResource] public RWStructuredBuffer<float> pcgD;
        [ShaderResource] public RWStructuredBuffer<float> pcgPartial;

        /// <summary>One partial sum per lane for the 64-thread block reduction.</summary>
        [GroupShared(64)] public float[] scratch;

        private const float MaxAlpha = 1e6f;

        private static bool IsFinite(float value)
        {
            return math.abs(value) < 1e30f;
        }

        private int Cell(int i, int j, int k)
        {
            return i + gridN * (j + gridN * k);
        }

        /// <summary>Number of in-domain neighbours that are not solid (air counts).</summary>
        private int NonSolidNeighbourCount(int i, int j, int k)
        {
            int count = 0;
            if (i > 0 && cellType[Cell(i - 1, j, k)] != 2) count++;
            if (i < gridN - 1 && cellType[Cell(i + 1, j, k)] != 2) count++;
            if (j > 0 && cellType[Cell(i, j - 1, k)] != 2) count++;
            if (j < gridN - 1 && cellType[Cell(i, j + 1, k)] != 2) count++;
            if (k > 0 && cellType[Cell(i, j, k - 1)] != 2) count++;
            if (k < gridN - 1 && cellType[Cell(i, j, k + 1)] != 2) count++;
            return count;
        }

        /// <summary>x = 0; r = rhs; z = r/diag; d = z; pcgPartial = block sums of r.z.</summary>
        [Kernel(64, 1, 1)]
        public void Init(uint3 id)
        {
            int index = (int)id.x;
            int lane = index & 63;
            int block = index >> 6;
            int cellCount = gridN * gridN * gridN;
            float contribution = 0f;
            if (index < cellCount)
            {
                int i = index % gridN;
                int rest = index / gridN;
                int j = rest % gridN;
                int k = rest / gridN;

                float diag = 1f;
                float rhsValue = 0f;
                if (cellType[index] == 1)
                {
                    int count = NonSolidNeighbourCount(i, j, k);
                    if (count > 0)
                    {
                        diag = (float)count;
                        rhsValue = rhs[index];
                    }
                }
                if (!IsFinite(rhsValue)) rhsValue = 0f;
                float x = 0f;
                float r = rhsValue;
                float z = r / diag;
                if (!IsFinite(z)) z = 0f;
                float d = z;
                pressure[index] = x;
                pcgR[index] = r;
                pcgZ[index] = z;
                pcgQ[index] = 0f;
                pcgD[index] = d;
                contribution = r * z;
                if (!IsFinite(contribution)) contribution = 0f;
            }

            scratch[lane] = contribution;
            Barriers.GroupMemoryBarrierWithGroupSync();
            for (int stride = 32; stride > 0; stride >>= 1)
            {
                if (lane < stride)
                    scratch[lane] = scratch[lane] + scratch[lane + stride];
                Barriers.GroupMemoryBarrierWithGroupSync();
            }
            if (lane == 0 && block < pcgBlockCount)
                pcgPartial[block] = scratch[0];
        }

        /// <summary>q = A*d (fluid row: diag*d - fluid-neighbour d; identity otherwise); pcgPartial = d.q.</summary>
        [Kernel(64, 1, 1)]
        public void ApplyA(uint3 id)
        {
            int index = (int)id.x;
            int lane = index & 63;
            int block = index >> 6;
            int cellCount = gridN * gridN * gridN;
            float contribution = 0f;
            if (index < cellCount)
            {
                int i = index % gridN;
                int rest = index / gridN;
                int j = rest % gridN;
                int k = rest / gridN;

                float d = pcgD[index];
                float q = d;
                if (cellType[index] == 1)
                {
                    int count = NonSolidNeighbourCount(i, j, k);
                    if (count > 0)
                    {
                        // Off-diagonal -1 only for fluid neighbours; air uses p_air = 0
                        // (it contributes to diag but not to the neighbour sum).
                        float neighbourSum = 0f;
                        if (i > 0)
                        {
                            int nb = index - 1;
                            if (cellType[nb] == 1) neighbourSum += pcgD[nb];
                        }
                        if (i < gridN - 1)
                        {
                            int nb = index + 1;
                            if (cellType[nb] == 1) neighbourSum += pcgD[nb];
                        }
                        if (j > 0)
                        {
                            int nb = index - gridN;
                            if (cellType[nb] == 1) neighbourSum += pcgD[nb];
                        }
                        if (j < gridN - 1)
                        {
                            int nb = index + gridN;
                            if (cellType[nb] == 1) neighbourSum += pcgD[nb];
                        }
                        if (k > 0)
                        {
                            int nb = index - gridN * gridN;
                            if (cellType[nb] == 1) neighbourSum += pcgD[nb];
                        }
                        if (k < gridN - 1)
                        {
                            int nb = index + gridN * gridN;
                            if (cellType[nb] == 1) neighbourSum += pcgD[nb];
                        }
                        q = (float)count * d - neighbourSum;
                    }
                }
                if (!IsFinite(q)) q = 0f;
                pcgQ[index] = q;
                contribution = d * q;
                if (!IsFinite(contribution)) contribution = 0f;
            }

            scratch[lane] = contribution;
            Barriers.GroupMemoryBarrierWithGroupSync();
            for (int stride = 32; stride > 0; stride >>= 1)
            {
                if (lane < stride)
                    scratch[lane] = scratch[lane] + scratch[lane + stride];
                Barriers.GroupMemoryBarrierWithGroupSync();
            }
            if (lane == 0 && block < pcgBlockCount)
                pcgPartial[block] = scratch[0];
        }

        /// <summary>x += alpha*d; r -= alpha*q; z = r/diag; pcgPartial = block sums of r.z.</summary>
        [Kernel(64, 1, 1)]
        public void UpdateXRZ(uint3 id)
        {
            int index = (int)id.x;
            int lane = index & 63;
            int block = index >> 6;
            int cellCount = gridN * gridN * gridN;
            float contribution = 0f;
            if (index < cellCount)
            {
                int i = index % gridN;
                int rest = index / gridN;
                int j = rest % gridN;
                int k = rest / gridN;

                float diag = 1f;
                if (cellType[index] == 1)
                {
                    int count = NonSolidNeighbourCount(i, j, k);
                    if (count > 0) diag = (float)count;
                }

                float rzCurrent = pcgScalarA[1];
                float dq = pcgScalarB[0];
                float alpha = rzCurrent / math.max(dq, 1e-20f);
                if (!IsFinite(alpha) || alpha < 0f) alpha = 0f;
                alpha = math.min(alpha, MaxAlpha);

                float x = pressure[index] + alpha * pcgD[index];
                float r = pcgR[index] - alpha * pcgQ[index];
                if (!IsFinite(x)) x = 0f;
                if (!IsFinite(r)) r = 0f;
                float z = r / diag;
                if (!IsFinite(z)) z = 0f;

                pressure[index] = x;
                pcgR[index] = r;
                pcgZ[index] = z;
                contribution = r * z;
                if (!IsFinite(contribution)) contribution = 0f;
            }

            scratch[lane] = contribution;
            Barriers.GroupMemoryBarrierWithGroupSync();
            for (int stride = 32; stride > 0; stride >>= 1)
            {
                if (lane < stride)
                    scratch[lane] = scratch[lane] + scratch[lane + stride];
                Barriers.GroupMemoryBarrierWithGroupSync();
            }
            if (lane == 0 && block < pcgBlockCount)
                pcgPartial[block] = scratch[0];
        }

        /// <summary>beta = clamp(max(B[1],0)/max(A[1],1e-20), 0, 2); d = z + beta*d.</summary>
        [Kernel(64, 1, 1)]
        public void UpdateD(uint3 id)
        {
            int index = (int)id.x;
            int cellCount = gridN * gridN * gridN;
            if (index >= cellCount) return;

            float rzNew = pcgScalarB[1];
            float rzOld = pcgScalarA[1];
            float beta = math.max(rzNew, 0f) / math.max(rzOld, 1e-20f);
            if (!IsFinite(beta)) beta = 0f;
            beta = math.clamp(beta, 0f, 2f);
            float d = pcgZ[index] + beta * pcgD[index];
            if (!IsFinite(d)) d = 0f;
            pcgD[index] = d;
        }

        /// <summary>pcgPartial = block sums of r.r (diagnostic residual; does not modify x/r/z/d).</summary>
        [Kernel(64, 1, 1)]
        public void Residual(uint3 id)
        {
            int index = (int)id.x;
            int lane = index & 63;
            int block = index >> 6;
            int cellCount = gridN * gridN * gridN;
            float contribution = 0f;
            if (index < cellCount)
            {
                float r = pcgR[index];
                contribution = r * r;
                // Keep a finite, visible sentinel (64 lanes * 1e20 < the 1e30 finite
                // guard used by the finalizer) so an overflowing residual is not
                // silently dropped to zero.
                if (!(math.abs(contribution) < 1e20f)) contribution = 1e20f;
            }

            scratch[lane] = contribution;
            Barriers.GroupMemoryBarrierWithGroupSync();
            for (int stride = 32; stride > 0; stride >>= 1)
            {
                if (lane < stride)
                    scratch[lane] = scratch[lane] + scratch[lane + stride];
                Barriers.GroupMemoryBarrierWithGroupSync();
            }
            if (lane == 0 && block < pcgBlockCount)
                pcgPartial[block] = scratch[0];
        }
    }

    /// <summary>
    /// PCG scalar finalizers. Kernels: <c>FinalizeRZInit</c>, <c>FinalizeDQ</c>,
    /// <c>FinalizeRZ</c>, <c>FinalizeResidual</c> (64x1x1, one group). Uniform:
    /// <c>pcgBlockCount</c>; SRV: <c>pcgPartial</c>; UAVs: <c>pcgScalarA</c>,
    /// <c>pcgScalarB</c>. FinalizeRZInit writes A[1] and B[1]; the iteration
    /// finalizers write B only (B[0]=d.q, B[1]=new r.z, B[2]=r.r).
    /// </summary>
    [Shader]
    public struct OceanFluidPcgFinalizeShader
    {
        public int pcgBlockCount;

        [ShaderResource] public StructuredBuffer<float> pcgPartial;
        [ShaderResource] public RWStructuredBuffer<float> pcgScalarA;
        [ShaderResource] public RWStructuredBuffer<float> pcgScalarB;

        /// <summary>One partial sum per lane for the 64-thread block reduction.</summary>
        [GroupShared(64)] public float[] scratch;

        private static bool IsFinite(float value)
        {
            return math.abs(value) < 1e30f;
        }

        /// <summary>FinalizeRZInit: A[1] = B[1] = r.z.</summary>
        [Kernel(64, 1, 1)]
        public void FinalizeRZInit(uint3 id)
        {
            int lane = (int)id.x;
            int blocks = math.clamp(pcgBlockCount, 0, 65536);
            float sum = 0f;
            for (int b = lane; b < blocks; b += 64)
            {
                float value = pcgPartial[b];
                if (IsFinite(value)) sum += value;
            }
            scratch[lane] = sum;
            Barriers.GroupMemoryBarrierWithGroupSync();
            for (int stride = 32; stride > 0; stride >>= 1)
            {
                if (lane < stride)
                    scratch[lane] = scratch[lane] + scratch[lane + stride];
                Barriers.GroupMemoryBarrierWithGroupSync();
            }
            if (lane == 0)
            {
                float total = scratch[0];
                if (!IsFinite(total)) total = 0f;
                total = math.max(total, 0f);
                pcgScalarA[1] = total;
                pcgScalarB[1] = total;
            }
        }

        /// <summary>FinalizeDQ: B[0] = d.q.</summary>
        [Kernel(64, 1, 1)]
        public void FinalizeDQ(uint3 id)
        {
            int lane = (int)id.x;
            int blocks = math.clamp(pcgBlockCount, 0, 65536);
            float sum = 0f;
            for (int b = lane; b < blocks; b += 64)
            {
                float value = pcgPartial[b];
                if (IsFinite(value)) sum += value;
            }
            scratch[lane] = sum;
            Barriers.GroupMemoryBarrierWithGroupSync();
            for (int stride = 32; stride > 0; stride >>= 1)
            {
                if (lane < stride)
                    scratch[lane] = scratch[lane] + scratch[lane + stride];
                Barriers.GroupMemoryBarrierWithGroupSync();
            }
            if (lane == 0)
            {
                float total = scratch[0];
                if (!IsFinite(total)) total = 0f;
                total = math.max(total, 0f);
                pcgScalarB[0] = total;
            }
        }

        /// <summary>FinalizeRZ: B[1] = new r.z.</summary>
        [Kernel(64, 1, 1)]
        public void FinalizeRZ(uint3 id)
        {
            int lane = (int)id.x;
            int blocks = math.clamp(pcgBlockCount, 0, 65536);
            float sum = 0f;
            for (int b = lane; b < blocks; b += 64)
            {
                float value = pcgPartial[b];
                if (IsFinite(value)) sum += value;
            }
            scratch[lane] = sum;
            Barriers.GroupMemoryBarrierWithGroupSync();
            for (int stride = 32; stride > 0; stride >>= 1)
            {
                if (lane < stride)
                    scratch[lane] = scratch[lane] + scratch[lane + stride];
                Barriers.GroupMemoryBarrierWithGroupSync();
            }
            if (lane == 0)
            {
                float total = scratch[0];
                if (!IsFinite(total)) total = 0f;
                total = math.max(total, 0f);
                pcgScalarB[1] = total;
            }
        }

        /// <summary>FinalizeResidual: B[2] = r.r.</summary>
        [Kernel(64, 1, 1)]
        public void FinalizeResidual(uint3 id)
        {
            int lane = (int)id.x;
            int blocks = math.clamp(pcgBlockCount, 0, 65536);
            float sum = 0f;
            for (int b = lane; b < blocks; b += 64)
            {
                float value = pcgPartial[b];
                if (IsFinite(value)) sum += value;
            }
            scratch[lane] = sum;
            Barriers.GroupMemoryBarrierWithGroupSync();
            for (int stride = 32; stride > 0; stride >>= 1)
            {
                if (lane < stride)
                    scratch[lane] = scratch[lane] + scratch[lane + stride];
                Barriers.GroupMemoryBarrierWithGroupSync();
            }
            if (lane == 0)
            {
                float total = scratch[0];
                if (!IsFinite(total)) total = 0f;
                total = math.max(total, 0f);
                pcgScalarB[2] = total;
            }
        }
    }
}
