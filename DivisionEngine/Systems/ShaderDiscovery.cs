//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Rendering;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace DivisionEngine.Editor.Systems
{
    /// <summary>
    /// Finds every engine <see cref="ShaderAttribute"/> struct in the loaded assemblies,
    /// excluding test/probe shaders that are compiled explicitly by their tests.
    /// </summary>
    internal static class ShaderDiscovery
    {
        /// <summary>
        /// Every non-generic engine shader struct known to the process, ordered by name.
        /// </summary>
        public static List<Type> Discover()
        {
            // A shader struct lives in Core (or in a script assembly); make sure the
            // engine assemblies are loaded before scanning.
            _ = typeof(RenderPipeline).Assembly;
            _ = typeof(ShaderDiscovery).Assembly;

            var types = new List<Type>();
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                string name = assembly.GetName().Name ?? string.Empty;
                if (!name.StartsWith("DivisionEngine", StringComparison.Ordinal)) continue;
                // The editor assembly's [Shader] structs are test-only probes (the CLI
                // compute probes and TerrainTest.TerrainMaterialProbe). They are compiled
                // explicitly by their tests and must not be preloaded or reloaded with the
                // engine shaders.
                if (string.Equals(name, "DivisionEngine.Editor", StringComparison.Ordinal)) continue;

                Type[] candidates;
                try
                {
                    candidates = assembly.GetTypes();
                }
                catch (ReflectionTypeLoadException ex)
                {
                    candidates = [.. ex.Types.Where(t => t is not null).Cast<Type>()];
                }

                foreach (Type type in candidates)
                {
                    if (!type.IsValueType || type.IsGenericTypeDefinition) continue;
                    if (type.GetCustomAttribute<ShaderAttribute>() is null) continue;
                    // Feature probes are compiled explicitly by `compute featuretest`;
                    // their shader model requirements differ (SM 6.5 / work graphs).
                    if (type.GetCustomAttribute<FeatureProbeAttribute>() is not null) continue;
                    if (type.GetCustomAttribute<System.Runtime.CompilerServices.CompilerGeneratedAttribute>() is not null) continue;
                    // Core's OceanWaveProbe is a CPU/GPU parity probe compiled explicitly by
                    // the ocean-wave CLI test; it is not a rendering shader, so keep it out of
                    // the background preload/reload sweep like the editor probes above.
                    if (string.Equals(type.FullName, "DivisionEngine.Rendering.Ocean.OceanWaveProbe", StringComparison.Ordinal)) continue;
                    types.Add(type);
                }
            }

            return [.. types.OrderBy(t => t.Name, StringComparer.Ordinal)];
        }
    }
}
