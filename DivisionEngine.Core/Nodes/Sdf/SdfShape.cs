//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
namespace DivisionEngine.Nodes.Sdf
{
    /// <summary>
    /// One evaluation of a signed distance field: the distance, the material index the
    /// winning primitive was tagged with, and the suggested preview colour.
    /// </summary>
    /// <param name="Distance">Signed distance; negative inside the surface.</param>
    /// <param name="Material">Material index, or -1 when no material is bound.</param>
    /// <param name="Color">Suggested RGBA colour for previews.</param>
    public readonly record struct SdfShapeSample(float Distance, int Material, float4 Color);

    /// <summary>
    /// A signed distance function produced by a geometry node. The shape is a pure
    /// function of position, so nodes can be composed (union, subtract, transform)
    /// without any GPU state.
    /// </summary>
    /// <remarks>
    /// A shape carries a material index and colour alongside its distance so a CPU
    /// preview can show materials without reaching back into the graph. The document
    /// evaluator in <c>DivisionEngine.Dsdf</c> uses the same sampling contract, which is
    /// what keeps the editor preview and an exported asset in agreement.
    /// </remarks>
    public sealed class SdfShape
    {
        private readonly Func<float3, SdfShapeSample> sampler;

        /// <summary>
        /// Creates a shape from a distance function.
        /// </summary>
        /// <param name="distance">Signed distance function; negative inside the shape.</param>
        /// <param name="color">Suggested RGBA colour used by previews.</param>
        /// <param name="description">Human readable description for debugging and previews.</param>
        public SdfShape(Func<float3, float> distance, float4 color, string description = "SDF")
            : this(point => new SdfShapeSample(distance(point), -1, color), color, description)
        {
        }

        /// <summary>
        /// Creates a shape from a full sampler, preserving material information.
        /// </summary>
        /// <param name="sampler">Signed distance and material sampler.</param>
        /// <param name="color">Suggested RGBA colour used when a sample has no material.</param>
        /// <param name="description">Human readable description for debugging and previews.</param>
        public SdfShape(Func<float3, SdfShapeSample> sampler, float4 color, string description = "SDF")
        {
            this.sampler = sampler ?? throw new ArgumentNullException(nameof(sampler));
            Color = color;
            Description = description;
        }

        /// <summary>Suggested RGBA colour for previews.</summary>
        public float4 Color { get; }

        /// <summary>Human readable description of the shape.</summary>
        public string Description { get; }

        /// <summary>
        /// Samples the field at a point, returning distance, material and colour in one
        /// call. Prefer this over <see cref="Evaluate"/> when materials matter.
        /// </summary>
        /// <param name="point">Position in shape space.</param>
        public SdfShapeSample Sample(float3 point) => sampler(point);

        /// <summary>
        /// Evaluates the signed distance at a point.
        /// </summary>
        /// <param name="point">Position in shape space.</param>
        /// <returns>Signed distance; negative inside the shape.</returns>
        public float Evaluate(float3 point) => sampler(point).Distance;

        /// <summary>
        /// Approximates the surface normal by central differences of the distance field.
        /// </summary>
        /// <param name="point">Position to sample.</param>
        /// <param name="epsilon">Offset used for each finite difference.</param>
        public float3 Normal(float3 point, float epsilon = 0.001f)
        {
            float dx = Evaluate(new float3(point.x + epsilon, point.y, point.z)) -
                       Evaluate(new float3(point.x - epsilon, point.y, point.z));
            float dy = Evaluate(new float3(point.x, point.y + epsilon, point.z)) -
                       Evaluate(new float3(point.x, point.y - epsilon, point.z));
            float dz = Evaluate(new float3(point.x, point.y, point.z + epsilon)) -
                       Evaluate(new float3(point.x, point.y, point.z - epsilon));
            float length = MathF.Sqrt(dx * dx + dy * dy + dz * dz);
            return length > 1e-8f ? new float3(dx / length, dy / length, dz / length) : new float3(0, 1, 0);
        }

        /// <summary>
        /// Returns a copy of this shape with a material binding applied to every sample.
        /// </summary>
        /// <param name="materialIndex">Material index to report.</param>
        /// <param name="color">Material colour used by previews.</param>
        /// <param name="description">Optional new description.</param>
        public SdfShape WithMaterial(int materialIndex, float4 color, string? description = null)
            => new(point =>
            {
                SdfShapeSample sample = sampler(point);
                return sample with { Material = materialIndex, Color = color };
            }, color, description ?? Description);
    }
}
