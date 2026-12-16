//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using System;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Marks a test-only shader or work graph used by <c>--cli compute featuretest</c>.
    /// </summary>
    /// <remarks>
    /// Feature probes are compiled explicitly by the feature test (some require shader
    /// model 6.5 or work graphs). Keeping them out of <see cref="Systems.ShaderDiscovery"/>
    /// and the CLI's generic shader discovery means the normal compile sweep, preload and
    /// reload still cover only the engine's own shaders, and the SM 6.5 probe does not
    /// fail a default shader-model-6.0 sweep.
    /// </remarks>
    [AttributeUsage(AttributeTargets.Struct, Inherited = false)]
    internal sealed class FeatureProbeAttribute : Attribute
    {
    }
}
