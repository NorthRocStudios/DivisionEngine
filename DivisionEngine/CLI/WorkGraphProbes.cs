//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// Probe work graphs for `DivisionEngine.Editor.exe --cli compute featuretest`.
//
// Both graphs stay inside the verified work-graph slice documented in
// DivisionTranslate's docs/MIGRATION.md: a broadcasting root that spawns thread
// nodes, and CPU-supplied input records on a broadcasting entry node. They only
// compile to lib_6_8 on devices that report shader model 6.8 and Work Graphs
// Tier 1.0; FeatureTest.cs checks Features.SupportsWorkGraphs before compiling.
//
#pragma warning disable CA1416 // Validate platform compatibility

using DivisionEngine.Graphics;

namespace DivisionEngine.Editor.CLI
{
    /// <summary>
    /// Record passed from <see cref="FeatureDoublingWorkGraph.Root"/> to its child
    /// thread node.
    /// </summary>
    public struct FeatureDoublingPayload
    {
        /// <summary>Value to double; also selects the output slot (<c>value - 1</c>).</summary>
        public uint value;
    }

    /// <summary>
    /// CPU-supplied input record for <see cref="FeatureCpuInputWorkGraph"/>.
    /// </summary>
    public struct FeatureCpuInputPayload
    {
        /// <summary>Value to double; also selects the output slot (<c>value - 1</c>).</summary>
        public uint value;
    }

    /// <summary>
    /// A broadcasting root (64 threads) that emits one thread-node record per
    /// thread with <c>value = thread + 1</c>; the child writes <c>value * 2</c> to
    /// <c>output[value - 1]</c>. The expected result is <c>output[i] = (i + 1) * 2</c>.
    /// </summary>
    [WorkGraph]
    [FeatureProbe]
    public struct FeatureDoublingWorkGraph
    {
        /// <summary>64 doubled values.</summary>
        [ShaderResource] public RWStructuredBuffer<uint> output;

        /// <summary>Broadcasting entry node that spawns one thread node per root thread.</summary>
        [Node(Launch = NodeLaunchType.Broadcasting, IsProgramEntry = true, ThreadsX = 64, ThreadsY = 1, ThreadsZ = 1, DispatchX = 1, DispatchY = 1, DispatchZ = 1)]
        public void Root(
            [SystemValue(NodeSystemValue.DispatchThreadID)] uint3 id,
            [MaxRecords(64)] NodeOutput<FeatureDoublingPayload> Child)
        {
            ThreadNodeOutputRecords<FeatureDoublingPayload> record = Child.GetThreadNodeOutputRecords(1);
            record.Get().value = id.x + 1u;
            record.OutputComplete();
        }

        /// <summary>Thread node that doubles each record and stores it by value.</summary>
        [Node(Launch = NodeLaunchType.Thread)]
        public void Child(ThreadNodeInputRecord<FeatureDoublingPayload> input)
        {
            uint value = input.Get().value;
            output[value - 1u] = value * 2u;
        }
    }

    /// <summary>
    /// A broadcasting entry node that consumes CPU-supplied input records (one
    /// graph launch per record) and writes <c>value * 2</c> to <c>output[value - 1]</c>.
    /// </summary>
    [WorkGraph]
    [FeatureProbe]
    public struct FeatureCpuInputWorkGraph
    {
        /// <summary>Output slots, one per distinct record value.</summary>
        [ShaderResource] public RWStructuredBuffer<uint> output;

        /// <summary>Entry node that receives one CPU input record per graph launch.</summary>
        [Node(Launch = NodeLaunchType.Broadcasting, IsProgramEntry = true, ThreadsX = 1, DispatchX = 1)]
        public void Root(
            [SystemValue(NodeSystemValue.DispatchThreadID)] uint3 id,
            DispatchNodeInputRecord<FeatureCpuInputPayload> input)
        {
            if (id.x == 0u)
            {
                uint value = input.Get().value;
                output[value - 1u] = value * 2u;
            }
        }
    }
}
