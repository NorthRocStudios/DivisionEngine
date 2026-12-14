//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
namespace DivisionEngine.Dsdf
{
    /// <summary>
    /// Applies a document's control defaults to its parameter slots. Hosts that render a
    /// DSDF asset directly (thumbnails, scene instances) use this so they see the same
    /// shape the Geometry Editor imports, where each control becomes a parameter node
    /// whose value defaults to the control's <c>default</c>.
    /// </summary>
    public static class DsdfControls
    {
        /// <summary>
        /// Returns a copy of <paramref name="source"/> whose control targets hold the
        /// controls' default values. The source document is not modified.
        /// </summary>
        /// <param name="source">Document to copy.</param>
        /// <returns>A control-defaulted copy.</returns>
        public static DsdfDocument ApplyDefaults(DsdfDocument source)
        {
            ArgumentNullException.ThrowIfNull(source);
            DsdfDocument result = Clone(source);
            foreach (DsdfControl control in result.Controls)
            {
                foreach (DsdfControlTarget target in control.Targets)
                {
                    if (target.NodeIndex < 0 || target.NodeIndex >= result.Nodes.Count) continue;
                    float[] parameters = result.Nodes[target.NodeIndex].Parameters;
                    if (target.ParamIndex < 0 || target.ParamIndex >= parameters.Length) continue;
                    parameters[target.ParamIndex] = control.DefaultValue;
                }
            }
            return result;
        }

        /// <summary>Creates a deep copy of a document.</summary>
        /// <param name="source">Document to copy.</param>
        /// <returns>An independent copy.</returns>
        public static DsdfDocument Clone(DsdfDocument source)
        {
            ArgumentNullException.ThrowIfNull(source);
            DsdfDocument copy = new()
            {
                VersionMajor = source.VersionMajor,
                VersionMinor = source.VersionMinor,
                Units = source.Units,
                Up = source.Up,
                Root = source.Root,
                Bounds = source.Bounds is null
                    ? null
                    : new DsdfBounds(source.Bounds.Min, source.Bounds.Max),
            };
            copy.Metadata.Name = source.Metadata.Name;
            copy.Metadata.Author = source.Metadata.Author;
            copy.Metadata.License = source.Metadata.License;
            copy.Metadata.Description = source.Metadata.Description;
            copy.Metadata.Source = source.Metadata.Source;
            copy.Metadata.Generator = source.Metadata.Generator;
            copy.Metadata.Created = source.Metadata.Created;
            copy.Metadata.Tags.AddRange(source.Metadata.Tags);

            foreach (DsdfNode node in source.Nodes)
                copy.Nodes.Add(new DsdfNode(node.Opcode, [.. node.Parameters], [.. node.Inputs]));
            foreach (DsdfMaterial material in source.Materials)
                copy.Materials.Add(CloneMaterial(material));
            foreach (DsdfControl control in source.Controls)
            {
                DsdfControl clone = new(control.Name, control.DefaultValue, control.Minimum, control.Maximum);
                clone.Targets.AddRange(control.Targets);
                copy.Controls.Add(clone);
            }
            return copy;
        }

        /// <summary>Creates a deep copy of one material.</summary>
        /// <param name="material">Material to copy.</param>
        /// <returns>An independent copy.</returns>
        public static DsdfMaterial CloneMaterial(DsdfMaterial material) => new()
        {
            Name = material.Name,
            BaseColor = material.BaseColor,
            Metallic = material.Metallic,
            Roughness = material.Roughness,
            Specular = material.Specular,
            Ior = material.Ior,
            Transmission = material.Transmission,
            AbsorptionColor = material.AbsorptionColor,
            AbsorptionDistance = material.AbsorptionDistance,
            Emission = material.Emission,
            EmissionStrength = material.EmissionStrength,
            NormalStrength = material.NormalStrength,
            Occlusion = material.Occlusion,
        };
    }
}
