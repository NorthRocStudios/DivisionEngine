//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Nodes.Sdf;

namespace DivisionEngine.Dsdf
{
    /// <summary>
    /// The scalar formulas of the DSDF operator table. Both the editor's shape-closure
    /// path and <see cref="DsdfEvaluator"/> call these helpers, so a graph and a written
    /// <c>.dsdf</c> file produce the same surface.
    /// </summary>
    /// <remarks>
    /// The formulas are transcribed from the published v0.1 reference implementation
    /// (<c>reference/dsdf.py</c>) including its conservative primitives. The reference
    /// evaluator has two known gaps that are documented on the corresponding helpers:
    /// it does not apply the conservative displacement-noise correction described in
    /// OPS.md, and it does not implement the reserved <c>transform</c> opcode. This
    /// implementation follows the reference for noise so the published conformance
    /// vectors agree.
    ///
    /// The link primitive follows iq's <c>sdLink</c>. The reference formula omitted the
    /// Z term, which collapsed the ring into a degenerate, infinitely extruded rim.
    ///
    /// The <c>onion</c> and <c>slice</c> modifiers are Division Engine additions to the
    /// operator table; they live here so the document evaluator, the shape closure used
    /// by previews and the GPU preview all share one definition.
    /// </remarks>
    internal static class DsdfShapeOps
    {
        private const float Epsilon = 1e-9f;

        /// <summary>Linear interpolation.</summary>
        internal static float Lerp(float a, float b, float t) => a + (b - a) * t;

        /// <summary>Polynomial smooth minimum with the format's single <c>smin</c> definition.</summary>
        internal static float Smin(float a, float b, float k)
        {
            if (k <= 0f) return MathF.Min(a, b);
            float h = 0.5f + 0.5f * (b - a) / k;
            h = Math.Clamp(h, 0f, 1f);
            return b + (a - b) * h - k * h * (1f - h);
        }

        /// <summary>Smooth maximum, defined as the negation of <see cref="Smin"/>.</summary>
        internal static float Smax(float a, float b, float k) => -Smin(-a, -b, k);

        /// <summary>Cartesian domain repetition wrap: <c>x - period * floor(x / period)</c>.</summary>
        internal static float Wrap(float x, float period)
        {
            if (period <= 0f) return x;
            return x - period * MathF.Floor(x / period);
        }

        /// <summary>Length of a three-component vector.</summary>
        internal static float Length3(float x, float y, float z) => MathF.Sqrt(x * x + y * y + z * z);

        /// <summary>
        /// Applies the inverse rotation of a normalized quaternion, matching the
        /// reference implementation's composition (SPEC §6.1).
        /// </summary>
        internal static float3 InverseRotate(float3 v, float qx, float qy, float qz, float qw)
        {
            float tx = 2f * (qy * v.z - qz * v.y);
            float ty = 2f * (qz * v.x - qx * v.z);
            float tz = 2f * (qx * v.y - qy * v.x);
            return new float3(
                v.x + qw * tx + (qy * tz - qz * ty),
                v.y + qw * ty + (qz * tx - qx * tz),
                v.z + qw * tz + (qx * ty - qy * tx));
        }

        /// <summary>
        /// Transforms a world point into the local space of a transform operator, using
        /// <c>p_local = R⁻¹ · (p − T) / S</c>.
        /// </summary>
        internal static float3 TransformPoint(uint opcode, float3 p, ReadOnlySpan<float> prm)
        {
            switch (opcode)
            {
                case DsdfOpcode.Translate:
                    return new float3(p.x - prm[0], p.y - prm[1], p.z - prm[2]);
                case DsdfOpcode.Rotate:
                {
                    float3 v = new(p.x, p.y, p.z);
                    // The v0.1 reference evaluator assumes unit quaternions and applies
                    // them as encoded; normalising here would move the surface of assets
                    // authored against that implementation. SPEC §3.1 says producers must
                    // write unit quaternions, so use the components as given.
                    return InverseRotate(v, prm[0], prm[1], prm[2], prm[3]);
                }
                case DsdfOpcode.Scale:
                    return new float3(p.x / NonZero(prm[0]), p.y / NonZero(prm[1]), p.z / NonZero(prm[2]));
                case DsdfOpcode.Mirror:
                {
                    int mask = (int)prm[0];
                    return new float3(
                        (mask & 1) != 0 ? MathF.Abs(p.x) : p.x,
                        (mask & 2) != 0 ? MathF.Abs(p.y) : p.y,
                        (mask & 4) != 0 ? MathF.Abs(p.z) : p.z);
                }
                case DsdfOpcode.Twist:
                {
                    float angle = prm[0] * p.y;
                    float c = MathF.Cos(angle);
                    float s = MathF.Sin(angle);
                    return new float3(c * p.x - s * p.z, p.y, s * p.x + c * p.z);
                }
                case DsdfOpcode.Elongate:
                    return new float3(
                        p.x - Math.Clamp(p.x, -prm[0], prm[0]),
                        p.y - Math.Clamp(p.y, -prm[1], prm[1]),
                        p.z - Math.Clamp(p.z, -prm[2], prm[2]));
                case DsdfOpcode.RepeatCartesian:
                    return new float3(Wrap(p.x, prm[0]), Wrap(p.y, prm[1]), Wrap(p.z, prm[2]));
                case DsdfOpcode.RepeatRadial:
                    return RadialRepeatPoint(p, prm[0], prm[1]);
                default:
                    return p;
            }
        }

        /// <summary>
        /// True when an operator evaluates its child at a different point, so a memoised
        /// evaluator must key the child by the transformed point rather than the parent's.
        /// </summary>
        internal static bool TransformsChildPoint(uint opcode) => opcode switch
        {
            DsdfOpcode.Translate or DsdfOpcode.Rotate or DsdfOpcode.Scale or DsdfOpcode.Mirror or
            DsdfOpcode.Twist or DsdfOpcode.Elongate or DsdfOpcode.RepeatCartesian or
            DsdfOpcode.RepeatRadial => true,
            _ => false,
        };

        /// <summary>
        /// Distance correction for a transform opcode. The v0.1 reference evaluator
        /// returns the child field unchanged for scale, so this implementation does the
        /// same to keep graph evaluation and written assets in agreement. Renderers that
        /// need a strictly safe step size apply a conservative global step scale derived
        /// from the operator bounds instead of changing the field here.
        /// </summary>
        internal static float TransformDistanceScale(uint opcode, ReadOnlySpan<float> prm)
        {
            _ = opcode;
            _ = prm;
            return 1f;
        }

        /// <summary>Value at the midpoint of a repeating field, when the point is outside a period.</summary>
        internal static float3 RadialRepeatPoint(float3 p, float count, float radius)
        {
            float angle = MathF.Atan2(p.z, p.x);
            float step = 2f * MathF.PI / MathF.Max(count, 1f);
            // The reference scalar evaluator truncates toward zero; match it exactly.
            int index = (int)(angle / step);
            float best = float.MaxValue;
            float3 bestPoint = p;
            for (int offset = -1; offset <= 1; offset++)
            {
                float a = (index + offset) * step;
                float ca = MathF.Cos(a);
                float sa = MathF.Sin(a);
                float3 q = new(ca * p.x + sa * p.z, p.y, -sa * p.x + ca * p.z);
                q = new float3(q.x - radius, q.y, q.z);
                float distance = q.x * q.x + q.y * q.y + q.z * q.z;
                if (distance < best)
                {
                    best = distance;
                    bestPoint = q;
                }
            }
            return bestPoint;
        }

        /// <summary>Evaluates a primitive or fractal operator that has no shape inputs.</summary>
        internal static float LeafDistance(uint opcode, float3 p, ReadOnlySpan<float> prm)
        {
            switch (opcode)
            {
                case DsdfOpcode.Sphere:
                    return Length3(p.x, p.y, p.z) - prm[0];
                case DsdfOpcode.Box:
                {
                    float qx = MathF.Abs(p.x) - prm[0];
                    float qy = MathF.Abs(p.y) - prm[1];
                    float qz = MathF.Abs(p.z) - prm[2];
                    float outside = Length3(MathF.Max(qx, 0f), MathF.Max(qy, 0f), MathF.Max(qz, 0f));
                    float inside = MathF.Min(MathF.Max(qx, MathF.Max(qy, qz)), 0f);
                    return outside + inside;
                }
                case DsdfOpcode.RoundedBox:
                {
                    float r = prm[3];
                    float qx = MathF.Abs(p.x) - prm[0] + r;
                    float qy = MathF.Abs(p.y) - prm[1] + r;
                    float qz = MathF.Abs(p.z) - prm[2] + r;
                    float outside = Length3(MathF.Max(qx, 0f), MathF.Max(qy, 0f), MathF.Max(qz, 0f));
                    float inside = MathF.Min(MathF.Max(qx, MathF.Max(qy, qz)), 0f);
                    return outside + inside - r;
                }
                case DsdfOpcode.Torus:
                {
                    float q = Length3(p.x, 0f, p.z) - prm[0];
                    return Length3(q, p.y, 0f) - prm[1];
                }
                case DsdfOpcode.Cylinder:
                {
                    float dx = MathF.Abs(Length3(p.x, 0f, p.z)) - prm[0];
                    float dy = MathF.Abs(p.y) - prm[1];
                    return MathF.Min(MathF.Max(dx, dy), 0f) +
                           Length3(MathF.Max(dx, 0f), MathF.Max(dy, 0f), 0f);
                }
                case DsdfOpcode.Capsule:
                {
                    float y = p.y - Math.Clamp(p.y, -prm[1], prm[1]);
                    return Length3(p.x, y, p.z) - prm[0];
                }
                case DsdfOpcode.Cone:
                {
                    float r = prm[0];
                    float h = prm[1];
                    float d1 = Length3(Length3(p.x, 0f, p.z) + r, p.y - h, 0f);
                    float d2 = Length3(Length3(p.x, 0f, p.z) - r, p.y + h, 0f) - 2f * r * h;
                    return MathF.Min(d1, d2) * 0.7071f;
                }
                case DsdfOpcode.Plane:
                {
                    float nx = prm[0];
                    float ny = prm[1];
                    float nz = prm[2];
                    float length = Length3(nx, ny, nz);
                    if (length < Epsilon) length = 1f;
                    return (p.x * nx + p.y * ny + p.z * nz) / length + prm[3];
                }
                case DsdfOpcode.Ellipsoid:
                {
                    float rx = NonZero(prm[0]);
                    float ry = NonZero(prm[1]);
                    float rz = NonZero(prm[2]);
                    float k0 = Length3(p.x / rx, p.y / ry, p.z / rz);
                    float k1 = Length3(p.x / (rx * rx), p.y / (ry * ry), p.z / (rz * rz));
                    if (k1 < Epsilon) k1 = 1e-9f;
                    return k0 * (k0 - 1f) / k1;
                }
                case DsdfOpcode.Pyramid:
                    return PyramidDistance(p, prm[0]);
                case DsdfOpcode.HexPrism:
                    return HexPrismDistance(p, prm[0], prm[1]);
                case DsdfOpcode.Link:
                    return LinkDistance(p, prm[0], prm[1], prm[2]);
                case DsdfOpcode.Mandelbulb:
                    return MandelbulbDistance(p, prm[0], (int)prm[1], prm[2]);
                case DsdfOpcode.MengerSponge:
                    return MengerSpongeDistance(p, prm[0], prm[1], (int)prm[2]);
                case DsdfOpcode.Mandelbox:
                    return MandelboxDistance(p, prm[0], prm[1], prm[2], (int)prm[3]);
                default:
                    throw new DsdfFormatException($"Opcode {DsdfOperators.Describe(opcode)} is not a leaf operator.");
            }
        }

        /// <summary>
        /// Evaluates any operator for the editor's closure path, where children are full
        /// shapes rather than precomputed distances.
        /// </summary>
        internal static SdfShapeSample Evaluate(
            uint opcode, float3 p, ReadOnlySpan<float> prm, IReadOnlyList<SdfShape> children, float4 fallbackColor)
        {
            switch (opcode)
            {
                // -- primitives and fractals -----------------------------------
                case >= DsdfOpcode.Sphere and <= DsdfOpcode.Link:
                case >= DsdfOpcode.Mandelbulb and <= DsdfOpcode.Mandelbox:
                    return new SdfShapeSample(LeafDistance(opcode, p, prm), -1, fallbackColor);

                // -- transforms ------------------------------------------------
                case DsdfOpcode.Translate:
                case DsdfOpcode.Rotate:
                case DsdfOpcode.Scale:
                case DsdfOpcode.Mirror:
                {
                    SdfShapeSample sample = children[0].Sample(TransformPoint(opcode, p, prm));
                    return sample with { Distance = sample.Distance * TransformDistanceScale(opcode, prm) };
                }

                // -- combines --------------------------------------------------
                case DsdfOpcode.Union:
                {
                    SdfShapeSample a = children[0].Sample(p);
                    SdfShapeSample b = children[1].Sample(p);
                    return a.Distance <= b.Distance ? a : b;
                }
                case DsdfOpcode.SmoothUnion:
                {
                    SdfShapeSample a = children[0].Sample(p);
                    SdfShapeSample b = children[1].Sample(p);
                    SdfShapeSample winner = a.Distance <= b.Distance ? a : b;
                    return winner with { Distance = Smin(a.Distance, b.Distance, prm[0]) };
                }
                case DsdfOpcode.Subtract:
                {
                    SdfShapeSample a = children[0].Sample(p);
                    SdfShapeSample b = children[1].Sample(p);
                    return a with { Distance = MathF.Max(a.Distance, -b.Distance) };
                }
                case DsdfOpcode.SmoothSubtract:
                {
                    SdfShapeSample a = children[0].Sample(p);
                    SdfShapeSample b = children[1].Sample(p);
                    return a with { Distance = Smax(a.Distance, -b.Distance, prm[0]) };
                }
                case DsdfOpcode.Intersect:
                {
                    SdfShapeSample a = children[0].Sample(p);
                    SdfShapeSample b = children[1].Sample(p);
                    // SPEC section 5.4: the max-winning operand supplies the
                    // material and colour; ties keep A, matching the CPU evaluator
                    // and the scene shader.
                    return b.Distance > a.Distance ? b : a;
                }
                case DsdfOpcode.SmoothIntersect:
                {
                    SdfShapeSample a = children[0].Sample(p);
                    SdfShapeSample b = children[1].Sample(p);
                    return a with { Distance = Smax(a.Distance, b.Distance, prm[0]) };
                }
                case DsdfOpcode.UnionList:
                {
                    SdfShapeSample best = children[0].Sample(p);
                    for (int i = 1; i < children.Count; i++)
                    {
                        SdfShapeSample candidate = children[i].Sample(p);
                        if (candidate.Distance < best.Distance) best = candidate;
                    }
                    return best;
                }
                case DsdfOpcode.SmoothUnionList:
                {
                    SdfShapeSample best = children[0].Sample(p);
                    float distance = best.Distance;
                    for (int i = 1; i < children.Count; i++)
                    {
                        SdfShapeSample candidate = children[i].Sample(p);
                        distance = Smin(distance, candidate.Distance, prm[0]);
                        if (candidate.Distance < best.Distance) best = candidate;
                    }
                    return best with { Distance = distance };
                }

                // -- modifiers -------------------------------------------------
                case DsdfOpcode.Round:
                {
                    SdfShapeSample sample = children[0].Sample(p);
                    return sample with { Distance = sample.Distance - prm[0] };
                }
                case DsdfOpcode.Shell:
                {
                    SdfShapeSample sample = children[0].Sample(p);
                    return sample with { Distance = MathF.Abs(sample.Distance) - prm[0] };
                }
                case DsdfOpcode.Onion:
                {
                    SdfShapeSample sample = children[0].Sample(p);
                    return sample with
                    {
                        Distance = OnionDistance(sample.Distance, prm[0], prm[1], prm[2]),
                    };
                }
                case DsdfOpcode.Slice:
                {
                    SdfShapeSample sample = children[0].Sample(p);
                    return sample with { Distance = SliceDistance(sample.Distance, p, prm) };
                }
                case DsdfOpcode.DisplaceNoise:
                {
                    // Matches the reference evaluator: the OPS.md conservative divisor is
                    // not applied to the field, only amp * noise is added.
                    SdfShapeSample sample = children[0].Sample(p);
                    float noise = Noise3(p.x * prm[1], p.y * prm[1], p.z * prm[1], (int)prm[3]);
                    return sample with { Distance = sample.Distance + prm[0] * noise };
                }
                case DsdfOpcode.Twist:
                {
                    float angle = prm[0] * p.y;
                    float c = MathF.Cos(angle);
                    float s = MathF.Sin(angle);
                    float3 q = new(c * p.x - s * p.z, p.y, s * p.x + c * p.z);
                    return children[0].Sample(q);
                }
                case DsdfOpcode.Elongate:
                {
                    float3 q = new(
                        p.x - Math.Clamp(p.x, -prm[0], prm[0]),
                        p.y - Math.Clamp(p.y, -prm[1], prm[1]),
                        p.z - Math.Clamp(p.z, -prm[2], prm[2]));
                    return children[0].Sample(q);
                }

                // -- repetition ------------------------------------------------
                case DsdfOpcode.RepeatCartesian:
                {
                    float3 q = new(Wrap(p.x, prm[0]), Wrap(p.y, prm[1]), Wrap(p.z, prm[2]));
                    return children[0].Sample(q);
                }
                case DsdfOpcode.RepeatRadial:
                {
                    // The reference evaluator repeats around Y and accepts the axis
                    // parameter without using it; the editor keeps the port for format
                    // fidelity and documents the limitation.
                    return children[0].Sample(RadialRepeatPoint(p, prm[0], prm[1]));
                }

                // -- material --------------------------------------------------
                case DsdfOpcode.SetMaterial:
                {
                    SdfShapeSample sample = children[0].Sample(p);
                    return sample with { Material = (int)prm[0], Color = fallbackColor };
                }

                default:
                {
                    // Unknown opcode: conservative union of the inputs (SPEC §3.2).
                    SdfShapeSample best = children[0].Sample(p);
                    for (int i = 1; i < children.Count; i++)
                    {
                        SdfShapeSample candidate = children[i].Sample(p);
                        if (candidate.Distance < best.Distance) best = candidate;
                    }
                    return best;
                }
            }
        }

        private static float NonZero(float value) => MathF.Abs(value) < Epsilon ? Epsilon : value;

        private static float PyramidDistance(float3 p, float h)
        {
            float m2 = h * h + 0.25f;
            float x = MathF.Abs(p.x);
            float y = p.y;
            float z = MathF.Abs(p.z);
            if (z > x) (x, z) = (z, x);
            x -= 0.5f;
            z -= 0.5f;
            float qx = z;
            float qy = h * y - 0.5f * x;
            float qz = h * x + 0.5f * y;
            float s = MathF.Max(-qx, 0f);
            float t = Math.Clamp((qy - 0.5f * z) / (m2 + 0.25f), 0f, 1f);
            float a = m2 * (qx + s) * (qx + s) + qy * qy;
            float b = m2 * (qx + 0.5f * t) * (qx + 0.5f * t) + (qy - m2 * t) * (qy - m2 * t);
            float d2 = MathF.Min(qy, -qx * m2 - qy * 0.5f) > 0f ? 0f : MathF.Min(a, b);
            float sign = MathF.Max(qz, -y) >= 0f ? 1f : -1f;
            return MathF.Sqrt((d2 + qz * qz) / m2) * sign;
        }

        private static float HexPrismDistance(float3 p, float radius, float halfHeight)
        {
            // Exact Z-aligned hexagonal prism. The cross-section term is the 2D hexagon
            // distance signed along the edge normal; subtracting the radius a second time
            // (as the prototype evaluator does) makes every point on the centre plane
            // negative, which turns the prism into a scene-filling blob.
            const float kx = -0.8660254f;
            const float ky = 0.5f;
            const float kz = 0.57735f;
            float px = MathF.Abs(p.x);
            float py = MathF.Abs(p.y);
            float dot2 = MathF.Min(kx * px + ky * py, 0f);
            px -= 2f * dot2 * kx;
            py -= 2f * dot2 * ky;
            px -= Math.Clamp(px, -kz * radius, kz * radius);
            py -= radius;
            float crossSection = Length3(px, py, 0f) * (py >= 0f ? 1f : -1f);
            float height = MathF.Abs(p.z) - halfHeight;
            return MathF.Min(MathF.Max(crossSection, height), 0f) +
                   Length3(MathF.Max(crossSection, 0f), MathF.Max(height, 0f), 0f);
        }

        /// <summary>
        /// Chain-link distance from iq's "Distance, Gradients, and Derivatives for 3D
        /// Signed Distance Functions": fold the point onto the nearest point of the Y
        /// segment, measure the distance to that slot in XY, then sweep a circular tube
        /// of radius <paramref name="r2"/> around it in Z.
        /// </summary>
        private static float LinkDistance(float3 p, float le, float r1, float r2)
        {
            float safeLength = MathF.Max(le, 0f);
            float qy = p.y - Math.Clamp(p.y, -safeLength, safeLength);
            float w = Length3(p.x, qy, 0f);
            return Length3(w - r1, p.z, 0f) - r2;
        }

        /// <summary>
        /// Repeats the child's shell at regular intervals. <paramref name="distance"/> is
        /// the child's signed distance, and the layers sit at every multiple of
        /// <paramref name="spacing"/> in |distance|, so the first shell is the surface
        /// itself. A count of one or more limits the pattern to that many shells on each
        /// side; a count of zero repeats it without limit.
        /// </summary>
        internal static float OnionDistance(float distance, float thickness, float spacing, float count)
        {
            float x = MathF.Abs(distance);
            float halfThickness = MathF.Max(thickness, 0f) * 0.5f;
            float period = MathF.Max(MathF.Abs(spacing), 1e-4f);
            int shells = (int)Math.Clamp(MathF.Floor(count + 0.5f), 0f, 1_000_000f);
            if (shells > 0 && x > (shells - 0.5f) * period)
                return x - ((shells - 1) * period + halfThickness);
            float layer = MathF.Floor(x / period + 0.5f);
            return MathF.Abs(x - layer * period) - halfThickness;
        }

        /// <summary>
        /// Cuts a field with an arbitrary plane. The plane is
        /// <c>dot(point, normalize(normal)) = offset</c>; everything on the normal's side
        /// of the plane is removed. A degenerate normal leaves the field uncut.
        /// </summary>
        internal static float SliceDistance(float distance, float3 point, ReadOnlySpan<float> prm)
        {
            float nx = prm[0];
            float ny = prm[1];
            float nz = prm[2];
            float length = Length3(nx, ny, nz);
            if (length < 1e-6f) return distance;
            float plane = (point.x * nx + point.y * ny + point.z * nz) / length - prm[3];
            return MathF.Max(distance, plane);
        }

        private static float MandelbulbDistance(float3 p, float power, int iterations, float bailout)
        {
            float zx = p.x;
            float zy = p.y;
            float zz = p.z;
            float dr = 1f;
            float r = 0f;
            int count = Math.Clamp(iterations, 1, DsdfLimits.MaxIterations);
            for (int i = 0; i < count; i++)
            {
                r = Length3(zx, zy, zz);
                if (r > MathF.Max(bailout, 1.1f)) break;
                float safe = MathF.Max(r, 1e-6f);
                float theta = MathF.Acos(Math.Clamp(zz / safe, -1f, 1f));
                float phi = MathF.Atan2(zy, zx);
                float zr = MathF.Pow(safe, power);
                dr = MathF.Pow(safe, power - 1f) * power * dr + 1f;
                theta *= power;
                phi *= power;
                float st = MathF.Sin(theta);
                zx = zr * st * MathF.Cos(phi) + p.x;
                zy = zr * st * MathF.Sin(phi) + p.y;
                zz = zr * MathF.Cos(theta) + p.z;
            }
            r = Length3(zx, zy, zz);
            return 0.5f * MathF.Log(MathF.Max(r, 1e-6f)) * r / MathF.Max(dr, 1e-6f);
        }

        private static float MengerSpongeDistance(float3 p, float size, float holeScale, int iterations)
        {
            float half = MathF.Max(size, 0.05f);
            float qx = p.x / half;
            float qy = p.y / half;
            float qz = p.z / half;
            float d = BoxDistance(qx, qy, qz, 1f);
            float s = 1f;
            int count = Math.Clamp(iterations, 0, DsdfLimits.MaxIterations);
            for (int i = 0; i < count; i++)
            {
                float ax = Wrap(qx * s, 2f) - 1f;
                float ay = Wrap(qy * s, 2f) - 1f;
                float az = Wrap(qz * s, 2f) - 1f;
                s *= MathF.Max(holeScale, 2f);
                float fx = MathF.Abs(1f - 3f * MathF.Abs(ax));
                float fy = MathF.Abs(1f - 3f * MathF.Abs(ay));
                float fz = MathF.Abs(1f - 3f * MathF.Abs(az));
                float da = MathF.Max(fx, fy);
                float db = MathF.Max(fy, fz);
                float dc = MathF.Max(fz, fx);
                float c = (MathF.Min(da, MathF.Min(db, dc)) - 1f) / s;
                d = MathF.Max(d, c);
            }
            return d * half;
        }

        private static float MandelboxDistance(float3 p, float scale, float minRadius, float foldLimit, int iterations)
        {
            // Ported from the reference vectorised evaluator, which is the only prototype
            // implementation of this opcode.
            float limit = MathF.Max(foldLimit, 0.1f);
            float safeScale = MathF.Abs(scale) < 1.1f ? -1.5f : scale;
            float radius = Math.Clamp(minRadius, 1e-3f, limit);
            float limitSq = limit * limit;
            float radiusSq = radius * radius;
            float zx = p.x;
            float zy = p.y;
            float zz = p.z;
            float dr = 1f;
            int count = Math.Clamp(iterations, 1, DsdfLimits.MaxIterations);
            for (int i = 0; i < count; i++)
            {
                zx = Math.Clamp(zx, -limit, limit) * 2f - zx;
                zy = Math.Clamp(zy, -limit, limit) * 2f - zy;
                zz = Math.Clamp(zz, -limit, limit) * 2f - zz;

                float r2 = zx * zx + zy * zy + zz * zz;
                float factor = r2 < radiusSq ? limitSq / radiusSq
                    : r2 < limitSq ? limitSq / MathF.Max(r2, 1e-9f)
                    : 1f;
                zx *= factor;
                zy *= factor;
                zz *= factor;
                dr *= factor;

                zx = zx * safeScale + p.x;
                zy = zy * safeScale + p.y;
                zz = zz * safeScale + p.z;
                dr = dr * MathF.Abs(safeScale) + 1f;
            }
            return Length3(zx, zy, zz) / MathF.Max(MathF.Abs(dr), 1e-6f);
        }

        private static float BoxDistance(float x, float y, float z, float half)
        {
            float qx = MathF.Abs(x) - half;
            float qy = MathF.Abs(y) - half;
            float qz = MathF.Abs(z) - half;
            return Length3(MathF.Max(qx, 0f), MathF.Max(qy, 0f), MathF.Max(qz, 0f)) +
                   MathF.Min(MathF.Max(qx, MathF.Max(qy, qz)), 0f);
        }

        /// <summary>Value noise in [-1,1], matching the reference implementation's hash.</summary>
        internal static float Noise3(float x, float y, float z, int seed)
        {
            int xi = (int)MathF.Floor(x);
            int yi = (int)MathF.Floor(y);
            int zi = (int)MathF.Floor(z);
            float xf = x - xi;
            float yf = y - yi;
            float zf = z - zi;
            float u = Fade(xf);
            float v = Fade(yf);
            float w = Fade(zf);

            float c000 = Hash3(xi, yi, zi, seed);
            float c100 = Hash3(xi + 1, yi, zi, seed);
            float c010 = Hash3(xi, yi + 1, zi, seed);
            float c110 = Hash3(xi + 1, yi + 1, zi, seed);
            float c001 = Hash3(xi, yi, zi + 1, seed);
            float c101 = Hash3(xi + 1, yi, zi + 1, seed);
            float c011 = Hash3(xi, yi + 1, zi + 1, seed);
            float c111 = Hash3(xi + 1, yi + 1, zi + 1, seed);

            float x00 = Lerp(c000, c100, u);
            float x10 = Lerp(c010, c110, u);
            float x01 = Lerp(c001, c101, u);
            float x11 = Lerp(c011, c111, u);
            float y0 = Lerp(x00, x10, v);
            float y1 = Lerp(x01, x11, v);
            return Lerp(y0, y1, w) * 2f - 1f;
        }

        private static float Fade(float t) => t * t * (3f - 2f * t);

        private static float Hash3(int i, int j, int k, int seed)
        {
            unchecked
            {
                long sum = (long)i * 374761393L + (long)j * 668265263L + (long)k * 2147483647L +
                           (long)seed * 1442695040888963407L;
                uint h = (uint)sum;
                h = (h ^ (h >> 13)) * 1274126177u;
                return ((h ^ (h >> 16)) & 0xFFFFFFu) / (float)0xFFFFFF;
            }
        }
    }
}
