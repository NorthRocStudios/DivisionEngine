//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// Probe shader for `DivisionEngine.Editor.exe --cli compute featuretest`.
//
// Adds a uniform to every element it touches. The async/compute-queue,
// command-list batching and fence probes in FeatureTest.cs dispatch it two or
// three times with different uniform values so the CPU reference can tell which
// dispatches ran and in which order.
//
#pragma warning disable CA1416 // Validate platform compatibility

using DivisionEngine.Graphics;

namespace DivisionEngine.Editor.CLI
{
    /// <summary>
    /// Adds <c>add</c> to each of the 64 elements in <c>output</c>. One 64-thread
    /// group covers the whole buffer, so the kernel needs no bounds check.
    /// </summary>
    [Shader]
    [FeatureProbe]
    public struct FeatureIncrementProbe
    {
        /// <summary>64-element buffer, read-modify-written in place.</summary>
        [ShaderResource] public RWStructuredBuffer<uint> output;

        /// <summary>Value added to each element by this dispatch.</summary>
        public uint add;

        /// <summary>Adds <c>add</c> to one element per thread.</summary>
        [Kernel(64, 1, 1)]
        public void Execute(uint3 id)
        {
            output[id.x] = output[id.x] + add;
        }
    }
}
