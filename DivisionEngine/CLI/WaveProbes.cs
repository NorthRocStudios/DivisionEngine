//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// Probe shaders for `DivisionEngine.Editor.exe --cli compute featuretest`.
//
//  - FeatureWaveGroupsharedProbe (shader model 6.0): 256-thread groups that use
//    the basic wave surface (GetLaneIndex/GetLaneCount, ActiveSum, PrefixSum,
//    ReadLaneFirst, ActiveBallot) and reduce a block through [GroupShared]
//    memory guarded by Barriers.GroupMemoryBarrierWithGroupSync.
//  - FeatureWaveMatchProbe (shader model 6.5): Wave.Match plus the
//    Wave.MultiPrefix* family, which DXC rejects under the default 6.0 profile.
//
// FeatureTest.cs builds the CPU references and compares every output word.
//
#pragma warning disable CA1416 // Validate platform compatibility

using DivisionEngine.Graphics;

namespace DivisionEngine.Editor.CLI
{
    /// <summary>
    /// Exercises the shader-model-6.0 wave basics and a groupshared reduction in
    /// one 256-thread kernel. Two groups are dispatched; each group's input values
    /// are <c>lane + 1 + group * 1000</c> so a cross-group leak in the reduction is
    /// visible against the CPU reference.
    /// </summary>
    /// <remarks>
    /// Per-lane output layout (10 uints, thread index = <c>group * 256 + lane</c>):
    /// lane, wave position, wave size, ActiveSum, PrefixSum, ReadLaneFirst,
    /// ballot.x, ballot.y, ballot.z, ballot.w.
    /// The groupshared block sum is written to <c>blocks[group]</c> by lane 0.
    /// </remarks>
    [Shader]
    [FeatureProbe]
    public struct FeatureWaveGroupsharedProbe
    {
        /// <summary>Per-thread wave results, 10 uints per thread.</summary>
        [ShaderResource] public RWStructuredBuffer<uint> output;

        /// <summary>One groupshared block sum per thread group.</summary>
        [ShaderResource] public RWStructuredBuffer<uint> blocks;

        /// <summary>256-entry groupshared scratch for the block sum.</summary>
        [GroupShared(256)] public uint[] scratch;

        /// <summary>Writes the per-lane wave results and the groupshared block sum.</summary>
        [Kernel(256, 1, 1)]
        public void Execute(uint3 id)
        {
            uint thread = id.x;
            uint lane = thread % 256u;
            uint group = thread / 256u;
            uint value = lane + 1u + group * 1000u;

            uint wavePos = Wave.GetLaneIndex();
            uint waveSize = Wave.GetLaneCount();
            uint waveSum = Wave.ActiveSum(value);
            uint prefix = Wave.PrefixSum(value);
            uint first = Wave.ReadLaneFirst(value);
            uint4 ballot = Wave.ActiveBallot((value % 2u) == 0u);

            uint b = thread * 10u;
            output[b + 0u] = lane;
            output[b + 1u] = wavePos;
            output[b + 2u] = waveSize;
            output[b + 3u] = waveSum;
            output[b + 4u] = prefix;
            output[b + 5u] = first;
            output[b + 6u] = ballot.x;
            output[b + 7u] = ballot.y;
            output[b + 8u] = ballot.z;
            output[b + 9u] = ballot.w;

            scratch[lane] = value;
            Barriers.GroupMemoryBarrierWithGroupSync();

            if (lane == 0u)
            {
                uint blockSum = 0u;
                for (uint i = 0u; i < 256u; i++)
                    blockSum += scratch[i];

                blocks[group] = blockSum;
            }
        }
    }

    /// <summary>
    /// Uses <c>Wave.Match</c> and <c>Wave.MultiPrefixSum/Product/CountBits</c>, which
    /// require shader model 6.5. A 64-thread group is dispatched so that a 32-lane
    /// device runs two waves and a 64-lane device runs one.
    /// </summary>
    /// <remarks>
    /// Per-lane output layout (10 uints): match mask (4 words), wave position,
    /// wave size, MultiPrefixSum, MultiPrefixProduct, MultiPrefixCountBits, lane.
    /// </remarks>
    [Shader]
    [FeatureProbe]
    public struct FeatureWaveMatchProbe
    {
        /// <summary>Per-thread results, 10 uints per thread.</summary>
        [ShaderResource] public RWStructuredBuffer<uint> output;

        /// <summary>Writes the Match mask and multi-prefix results for this lane.</summary>
        [Kernel(64, 1, 1)]
        public void Execute(uint3 id)
        {
            uint lane = id.x;
            uint wavePos = Wave.GetLaneIndex();
            uint waveSize = Wave.GetLaneCount();
            uint group = wavePos / 4u;

            uint4 match = Wave.Match(group);
            uint4 mask = Wave.ActiveBallot(true);

            uint value = wavePos + 1u;
            uint sum = Wave.MultiPrefixSum(value, mask);
            uint product = Wave.MultiPrefixProduct(value, mask);
            uint count = Wave.MultiPrefixCountBits(true, mask);

            uint b = lane * 10u;
            output[b + 0u] = match.x;
            output[b + 1u] = match.y;
            output[b + 2u] = match.z;
            output[b + 3u] = match.w;
            output[b + 4u] = wavePos;
            output[b + 5u] = waveSize;
            output[b + 6u] = sum;
            output[b + 7u] = product;
            output[b + 8u] = count;
            output[b + 9u] = lane;
        }
    }
}
