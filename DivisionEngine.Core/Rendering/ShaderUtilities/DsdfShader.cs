//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.MathLib;

namespace DivisionEngine.Rendering.ShaderUtilities
{
    /// <summary>
    /// Shader-side scalar formulas from the DSDF operator table. These mirror the CPU
    /// evaluator (<c>DsdfShapeOps</c>) and the DSDF preview shader so a model looks the
    /// same in the Geometry Editor, its thumbnail and a scene instance.
    /// </summary>
    public static class DsdfShader
    {
        /// <summary>Polynomial smooth minimum shared by smooth combines.</summary>
        public static float Smin(float a, float b, float k)
        {
            if (k <= 0f) return math.min(a, b);
            float h = math.clamp(0.5f + 0.5f * (b - a) / k, 0f, 1f);
            return b + (a - b) * h - k * h * (1f - h);
        }

        /// <summary>Smooth maximum, the negation of <see cref="Smin"/>.</summary>
        public static float Smax(float a, float b, float k)
        {
            return -Smin(-a, -b, k);
        }

        /// <summary>
        /// Applies one DSDF domain transform to a point. This is the chain form used by
        /// the flattened scene program: the same transform operators that wrap a child in
        /// the document act on the query point here.
        /// </summary>
        public static float3 ChainPoint(float3 p, int op, float4 prm)
        {
            if (op == 0x0101) return p - prm.xyz;
            if (op == 0x0102)
            {
                float tx = 2f * (prm.y * p.z - prm.z * p.y);
                float ty = 2f * (prm.z * p.x - prm.x * p.z);
                float tz = 2f * (prm.x * p.y - prm.y * p.x);
                return new float3(
                    p.x + prm.w * tx + (prm.y * tz - prm.z * ty),
                    p.y + prm.w * ty + (prm.z * tx - prm.x * tz),
                    p.z + prm.w * tz + (prm.x * ty - prm.y * tx));
            }
            if (op == 0x0103)
            {
                float sx = math.abs(prm.x) < 1e-9f ? 1e-9f : prm.x;
                float sy = math.abs(prm.y) < 1e-9f ? 1e-9f : prm.y;
                float sz = math.abs(prm.z) < 1e-9f ? 1e-9f : prm.z;
                return new float3(p.x / sx, p.y / sy, p.z / sz);
            }
            if (op == 0x0105)
            {
                int mask = (int)prm.x;
                return new float3(
                    (mask & 1) != 0 ? math.abs(p.x) : p.x,
                    (mask & 2) != 0 ? math.abs(p.y) : p.y,
                    (mask & 4) != 0 ? math.abs(p.z) : p.z);
            }
            if (op == 0x0304)
            {
                float angle = prm.x * p.y;
                float c = math.cos(angle);
                float s = math.sin(angle);
                return new float3(c * p.x - s * p.z, p.y, s * p.x + c * p.z);
            }
            if (op == 0x0305)
            {
                return p - math.clamp(p, -prm.xyz, prm.xyz);
            }
            if (op == 0x0401)
            {
                float3 q = p;
                if (prm.x > 0f) q.x = q.x - prm.x * math.floor(q.x / prm.x);
                if (prm.y > 0f) q.y = q.y - prm.y * math.floor(q.y / prm.y);
                if (prm.z > 0f) q.z = q.z - prm.z * math.floor(q.z / prm.z);
                return q;
            }
            if (op == 0x0402)
            {
                float count = math.max(prm.x, 1f);
                float radius = prm.y;
                float angle = math.atan2(p.z, p.x);
                float step = 6.283185307f / count;
                int index = (int)(angle / step);
                float best = 1e20f;
                float3 bestPoint = p;
                for (int n = -1; n <= 1; n++)
                {
                    float a = (index + n) * step;
                    float ca = math.cos(a);
                    float sa = math.sin(a);
                    float3 r = new float3(ca * p.x + sa * p.z, p.y, -sa * p.x + ca * p.z);
                    r.x -= radius;
                    float d2 = math.dot(r, r);
                    if (d2 < best)
                    {
                        best = d2;
                        bestPoint = r;
                    }
                }
                return bestPoint;
            }
            return p;
        }

        /// <summary>Distance for a DSDF primitive opcode (<c>0x0001..0x000C</c>).</summary>
        public static float Primitive(int op, float3 p, float4 prm)
        {
            if (op == 0x0001)
                return math.length(p) - prm.x;
            if (op == 0x0002 || op == 0x0003)
            {
                float r = op == 0x0003 ? prm.w : 0f;
                float3 q = math.abs(p) - prm.xyz + r;
                return math.length(math.max(q, new float3(0f, 0f, 0f))) +
                       math.min(math.max(q.x, math.max(q.y, q.z)), 0f) - r;
            }
            if (op == 0x0004)
            {
                float q = math.length(new float3(p.x, 0f, p.z)) - prm.x;
                return math.length(new float3(q, p.y, 0f)) - prm.y;
            }
            if (op == 0x0005)
            {
                float dx = math.abs(math.length(new float2(p.x, p.z))) - prm.x;
                float dy = math.abs(p.y) - prm.y;
                return math.min(math.max(dx, dy), 0f) +
                       math.length(new float2(math.max(dx, 0f), math.max(dy, 0f)));
            }
            if (op == 0x0006)
            {
                float y = p.y - math.clamp(p.y, -prm.y, prm.y);
                return math.length(new float3(p.x, y, p.z)) - prm.x;
            }
            if (op == 0x0007)
            {
                float horizontal = math.length(new float2(p.x, p.z));
                float d1 = math.length(new float3(horizontal + prm.x, p.y - prm.y, 0f));
                float d2 = math.length(new float3(horizontal - prm.x, p.y + prm.y, 0f)) -
                           2f * prm.x * prm.y;
                return math.min(d1, d2) * 0.7071f;
            }
            if (op == 0x0008)
            {
                float len = math.max(math.length(prm.xyz), 1e-9f);
                return math.dot(p, prm.xyz) / len + prm.w;
            }
            if (op == 0x0009)
            {
                float3 r = math.max(math.abs(prm.xyz), new float3(1e-6f, 1e-6f, 1e-6f));
                float k0 = math.length(p / r);
                float k1 = math.max(math.length(p / (r * r)), 1e-9f);
                return k0 * (k0 - 1f) / k1;
            }
            if (op == 0x000A)
            {
                float h = prm.x;
                float m2 = h * h + 0.25f;
                float x = math.abs(p.x);
                float y = p.y;
                float z = math.abs(p.z);
                if (z > x)
                {
                    float temp = x;
                    x = z;
                    z = temp;
                }
                x -= 0.5f;
                z -= 0.5f;
                float qx = z;
                float qy = h * y - 0.5f * x;
                float qz = h * x + 0.5f * y;
                float s = math.max(-qx, 0f);
                float t = math.clamp((qy - 0.5f * z) / (m2 + 0.25f), 0f, 1f);
                float a = m2 * (qx + s) * (qx + s) + qy * qy;
                float b = m2 * (qx + 0.5f * t) * (qx + 0.5f * t) +
                          (qy - m2 * t) * (qy - m2 * t);
                float d2 = math.min(qy, -qx * m2 - qy * 0.5f) > 0f ? 0f : math.min(a, b);
                float sign = math.max(qz, -y) >= 0f ? 1f : -1f;
                return math.sqrt((d2 + qz * qz) / m2) * sign;
            }
            if (op == 0x000B)
            {
                float kx = -0.8660254f;
                float ky = 0.5f;
                float kz = 0.57735f;
                float px = math.abs(p.x);
                float py = math.abs(p.y);
                float dot2 = math.min(kx * px + ky * py, 0f);
                px -= 2f * dot2 * kx;
                py -= 2f * dot2 * ky;
                px -= math.clamp(px, -kz * prm.x, kz * prm.x);
                py -= prm.x;
                float crossSection = math.length(new float2(px, py)) * (py >= 0f ? 1f : -1f);
                float height = math.abs(p.z) - prm.y;
                return math.min(math.max(crossSection, height), 0f) +
                       math.length(new float2(math.max(crossSection, 0f), math.max(height, 0f)));
            }
            if (op == 0x000C)
            {
                float le = math.max(prm.x, 0f);
                float qy = p.y - math.clamp(p.y, -le, le);
                float w = math.length(new float2(p.x, qy));
                return math.length(new float2(w - prm.y, p.z)) - prm.z;
            }
            return 1e6f;
        }

        /// <summary>Distance for a DSDF fractal opcode (<c>0x0501..0x0503</c>).</summary>
        public static float Fractal(int op, float3 p, float4 prm)
        {
            if (op == 0x0501)
            {
                float power = prm.x;
                int iterations = (int)math.clamp(prm.y, 1f, 256f);
                float bailout = math.max(prm.z, 1.1f);
                float3 z = p;
                float dr = 1f;
                float r = 0f;
                for (int i = 0; i < iterations; i++)
                {
                    r = math.length(z);
                    if (r > bailout) break;
                    float safe = math.max(r, 1e-6f);
                    float theta = math.acos(math.clamp(z.z / safe, -1f, 1f));
                    float phi = math.atan2(z.y, z.x);
                    float zr = math.pow(safe, power);
                    dr = math.pow(safe, power - 1f) * power * dr + 1f;
                    theta *= power;
                    phi *= power;
                    float st = math.sin(theta);
                    z = new float3(zr * st * math.cos(phi),
                        zr * st * math.sin(phi), zr * math.cos(theta)) + p;
                }
                r = math.length(z);
                return 0.5f * math.log(math.max(r, 1e-6f)) * r / math.max(dr, 1e-6f);
            }
            if (op == 0x0502)
            {
                float size = math.max(prm.x, 0.05f);
                float hole = math.max(prm.y, 2f);
                int iterations = (int)math.clamp(prm.z, 0f, 64f);
                float3 q = p / size;
                float3 qabs = math.abs(q) - new float3(1f, 1f, 1f);
                float d = math.length(math.max(qabs, new float3(0f, 0f, 0f))) +
                          math.min(math.max(qabs.x, math.max(qabs.y, qabs.z)), 0f);
                float s = 1f;
                for (int i = 0; i < iterations; i++)
                {
                    float3 a = q * s - 2f * math.floor(q * s / 2f) - new float3(1f, 1f, 1f);
                    s *= hole;
                    float3 f = math.abs(new float3(1f, 1f, 1f) -
                                        3f * math.abs(a));
                    float c = (math.min(math.max(f.x, f.y),
                                         math.min(math.max(f.y, f.z), math.max(f.z, f.x))) - 1f) / s;
                    d = math.max(d, c);
                }
                return d * size;
            }
            if (op == 0x0503)
            {
                float scale = prm.x;
                float limit = math.max(prm.z, 0.1f);
                float safeScale = math.abs(scale) < 1.1f ? -1.5f : scale;
                float radius = math.clamp(prm.y, 1e-3f, limit);
                int iterations = (int)math.clamp(prm.w, 1f, 64f);
                float limitSq = limit * limit;
                float radiusSq = radius * radius;
                float3 z = p;
                float dr = 1f;
                for (int i = 0; i < iterations; i++)
                {
                    z = math.clamp(z, -limit, limit) * 2f - z;
                    float r2 = math.dot(z, z);
                    float factor = r2 < radiusSq
                        ? limitSq / math.max(radiusSq, 1e-12f)
                        : (r2 < limitSq ? limitSq / math.max(r2, 1e-9f) : 1f);
                    z *= factor;
                    dr *= factor;
                    z = z * safeScale + p;
                    dr = dr * math.abs(safeScale) + 1f;
                }
                return math.length(z) / math.max(math.abs(dr), 1e-6f);
            }
            return 1e6f;
        }

        /// <summary>Onion modifier: repeats a shell at multiples of the spacing.</summary>
        public static float Onion(float distance, float4 prm)
        {
            float x = math.abs(distance);
            float halfThickness = math.max(prm.x, 0f) * 0.5f;
            float period = math.max(math.abs(prm.y), 1e-4f);
            int shells = (int)math.clamp(math.floor(prm.z + 0.5f), 0f, 1000000f);
            if (shells > 0 && x > (shells - 0.5f) * period)
                return x - ((shells - 1) * period + halfThickness);
            float layer = math.floor(x / period + 0.5f);
            return math.abs(x - layer * period) - halfThickness;
        }

        /// <summary>Slice modifier: keeps the half-space opposite the plane normal.</summary>
        public static float Slice(float distance, float3 p, float4 prm)
        {
            float normalLength = math.length(prm.xyz);
            if (normalLength < 1e-6f) return distance;
            return math.max(distance, math.dot(p, prm.xyz) / normalLength - prm.w);
        }

        /// <summary>Value noise in <c>[-1,1]</c>, matching the DSDF reference hash.</summary>
        public static float Noise3(float3 p, int seed)
        {
            int xi = (int)math.floor(p.x);
            int yi = (int)math.floor(p.y);
            int zi = (int)math.floor(p.z);
            float xf = p.x - xi;
            float yf = p.y - yi;
            float zf = p.z - zi;
            float u = xf * xf * (3f - 2f * xf);
            float v = yf * yf * (3f - 2f * yf);
            float w = zf * zf * (3f - 2f * zf);
            float c000 = Hash3(xi, yi, zi, seed);
            float c100 = Hash3(xi + 1, yi, zi, seed);
            float c010 = Hash3(xi, yi + 1, zi, seed);
            float c110 = Hash3(xi + 1, yi + 1, zi, seed);
            float c001 = Hash3(xi, yi, zi + 1, seed);
            float c101 = Hash3(xi + 1, yi, zi + 1, seed);
            float c011 = Hash3(xi, yi + 1, zi + 1, seed);
            float c111 = Hash3(xi + 1, yi + 1, zi + 1, seed);
            float x00 = math.lerp(c000, c100, u);
            float x10 = math.lerp(c010, c110, u);
            float x01 = math.lerp(c001, c101, u);
            float x11 = math.lerp(c011, c111, u);
            float y0 = math.lerp(x00, x10, v);
            float y1 = math.lerp(x01, x11, v);
            return math.lerp(y0, y1, w) * 2f - 1f;
        }

        private static float Hash3(int i, int j, int k, int seed)
        {
            uint h = (uint)i * 374761393u + (uint)j * 668265263u +
                     (uint)k * 2147483647u + (uint)seed * 0xf767814fu;
            h = (h ^ (h >> 13)) * 1274126177u;
            return (float)((h ^ (h >> 16)) & 0xFFFFFFu) / 16777215f;
        }
    }
}
