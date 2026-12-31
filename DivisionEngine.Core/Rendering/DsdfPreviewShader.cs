//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Graphics;

namespace DivisionEngine.Rendering
{
    /// <summary>
    /// One expanded instruction in the GPU DSDF preview program. The program is a small
    /// postfix stack machine: leaves push a field value, combines pop two and push one,
    /// and unary operators read/write the top of stack. Point-dependent instructions
    /// carry a range into <see cref="DsdfPreviewChainOp"/> describing the domain
    /// transforms from the root to that node.
    /// </summary>
    public struct DsdfPreviewNode
    {
        /// <summary>Operator parameters, up to four floats.</summary>
        public float4 Parameters;
        /// <summary>DSDF opcode (primitives, combines, modifiers, set_material).</summary>
        public int Op;
        /// <summary>Material index for set_material; -1 for primitives.</summary>
        public int Material;
        /// <summary>First entry in the domain-op chain buffer, for leaves and noise.</summary>
        public int ChainStart;
        /// <summary>Number of domain ops in the chain, for leaves and noise.</summary>
        public int ChainCount;
    }

    /// <summary>One domain transform in the GPU preview point chain.</summary>
    public struct DsdfPreviewChainOp
    {
        /// <summary>Operator parameters.</summary>
        public float4 Parameters;
        /// <summary>DSDF transform/repetition opcode.</summary>
        public int Op;
        /// <summary>Alignment padding.</summary>
        public int Pad0;
        /// <summary>Alignment padding.</summary>
        public int Pad1;
        /// <summary>Alignment padding.</summary>
        public int Pad2;
    }

    /// <summary>One material row for the GPU preview shader.</summary>
    public struct DsdfPreviewMaterial
    {
        /// <summary>Linear RGBA base colour.</summary>
        public float4 BaseColor;
        /// <summary>Linear RGBA emission.</summary>
        public float4 Emission;
        /// <summary>Metallic response.</summary>
        public float Metallic;
        /// <summary>Roughness.</summary>
        public float Roughness;
        /// <summary>Multiplier on <see cref="Emission"/>; 0 disables emission.</summary>
        public float EmissionStrength;
        /// <summary>Alignment padding.</summary>
        public int Pad0;
    }

    /// <summary>
    /// GPU DSDF preview renderer. The binding layout (uniforms and resources) is declared
    /// here as a normal DivisionCompute <c>[Shader]</c>; the HLSL is supplied by
    /// <see cref="HlslSource"/> because it needs dynamic local-array stack storage that the
    /// C#-to-HLSL translator does not currently emit. The shader is compiled once through
    /// <see cref="DivisionShaderCompiler"/> and dispatched from the Geometry Editor's
    /// preview pane, with the CPU raymarcher as fallback.
    /// </summary>
    [Shader(GenerateDescriptor = false)]
    public struct DsdfPreviewShader
    {
        /// <summary>width, height, tan(fov/2), max distance.</summary>
        public float4 params0;
        /// <summary>node count, chain count, material count, max ray steps.</summary>
        public float4 params1;
        /// <summary>Camera origin.</summary>
        public float4 cameraOrigin;
        /// <summary>Camera forward vector.</summary>
        public float4 cameraForward;
        /// <summary>Camera right vector.</summary>
        public float4 cameraRight;
        /// <summary>Camera up vector.</summary>
        public float4 cameraUp;
        /// <summary>Sun direction.</summary>
        public float4 sunDirection;
        /// <summary>Sun radiance.</summary>
        public float4 sunRadiance;

        /// <summary>Expanded instruction list.</summary>
        [ShaderResource] public StructuredBuffer<DsdfPreviewNode> nodes;
        /// <summary>Domain-op chains.</summary>
        [ShaderResource] public StructuredBuffer<DsdfPreviewChainOp> chainOps;
        /// <summary>Material table.</summary>
        [ShaderResource] public StructuredBuffer<DsdfPreviewMaterial> materials;
        /// <summary>Output pixels.</summary>
        [ShaderResource] public RWTexture2D<float4> outputTexture;

        /// <summary>
        /// Layout-only kernel declaration. The actual HLSL lives in <see cref="HlslSource"/>
        /// and is compiled against this struct's reflected resource/uniform layout.
        /// </summary>
        [Kernel(8, 8, 1)]
        public void Execute(uint3 id)
        {
        }
    }

    /// <summary>
    /// Hand-written HLSL shared by every preview. It evaluates the flattened DSDF
    /// program with a tiny local stack, ray-marches it and shades the result with the
    /// same metallic/roughness BRDF the CPU preview uses.
    /// </summary>
    /// <remarks>
    /// Kept outside <see cref="DsdfPreviewShader"/> so the shader translator does not emit
    /// the source string as an HLSL constant. The struct stays a layout-only declaration;
    /// callers compile this source with <see cref="DivisionShaderCompiler"/> against the
    /// struct's reflected bindings.
    /// </remarks>
    public static class DsdfPreviewShaderSource
    {
        public const string HlslSource =
            """
            struct PreviewNode
            {
                float4 Parameters;
                int Op;
                int Material;
                int ChainStart;
                int ChainCount;
            };

            struct PreviewChainOp
            {
                float4 Parameters;
                int Op;
                int Pad0;
                int Pad1;
                int Pad2;
            };

            struct PreviewMaterial
            {
                float4 BaseColor;
                float4 Emission;
                float Metallic;
                float Roughness;
                float EmissionStrength;
                int Pad0;
            };

            cbuffer DivisionParams : register(b0)
            {
                float4 params0;
                float4 params1;
                float4 cameraOrigin;
                float4 cameraForward;
                float4 cameraRight;
                float4 cameraUp;
                float4 sunDirection;
                float4 sunRadiance;
            };

            StructuredBuffer<PreviewNode> nodes : register(t0);
            StructuredBuffer<PreviewChainOp> chainOps : register(t1);
            StructuredBuffer<PreviewMaterial> materials : register(t2);
            RWTexture2D<float4> outputTexture : register(u0);

            #define PI 3.14159265f
            #define MAX_STACK 48

            float3 ApplyChain(float3 p, int start, int count)
            {
                [loop]
                for (int i = 0; i < count; i++)
                {
                    PreviewChainOp op = chainOps[start + i];
                    float4 q = op.Parameters;
                    if (op.Op == 0x0101)
                    {
                        p -= q.xyz;
                    }
                    else if (op.Op == 0x0102)
                    {
                        // Reference scalar evaluator quaternion composition.
                        float tx = 2.0f * (q.y * p.z - q.z * p.y);
                        float ty = 2.0f * (q.z * p.x - q.x * p.z);
                        float tz = 2.0f * (q.x * p.y - q.y * p.x);
                        p = float3(
                            p.x + q.w * tx + (q.y * tz - q.z * ty),
                            p.y + q.w * ty + (q.z * tx - q.x * tz),
                            p.z + q.w * tz + (q.x * ty - q.y * tx));
                    }
                    else if (op.Op == 0x0103)
                    {
                        p /= float3(abs(q.x) < 1e-9f ? 1e-9f : q.x,
                                    abs(q.y) < 1e-9f ? 1e-9f : q.y,
                                    abs(q.z) < 1e-9f ? 1e-9f : q.z);
                    }
                    else if (op.Op == 0x0105)
                    {
                        int mask = (int)q.x;
                        p.x = (mask & 1) != 0 ? abs(p.x) : p.x;
                        p.y = (mask & 2) != 0 ? abs(p.y) : p.y;
                        p.z = (mask & 4) != 0 ? abs(p.z) : p.z;
                    }
                    else if (op.Op == 0x0304)
                    {
                        float angle = q.x * p.y;
                        float c = cos(angle);
                        float s = sin(angle);
                        p = float3(c * p.x - s * p.z, p.y, s * p.x + c * p.z);
                    }
                    else if (op.Op == 0x0305)
                    {
                        p -= clamp(p, -q.xyz, q.xyz);
                    }
                    else if (op.Op == 0x0401)
                    {
                        if (q.x > 0.0f) p.x = p.x - q.x * floor(p.x / q.x);
                        if (q.y > 0.0f) p.y = p.y - q.y * floor(p.y / q.y);
                        if (q.z > 0.0f) p.z = p.z - q.z * floor(p.z / q.z);
                    }
                    else if (op.Op == 0x0402)
                    {
                        float count2 = max(q.x, 1.0f);
                        float radius = q.y;
                        float angle = atan2(p.z, p.x);
                        float stepAngle = 2.0f * PI / count2;
                        int index = (int)(angle / stepAngle);
                        float best = 1e20f;
                        float3 bestPoint = p;
                        [loop]
                        for (int n = -1; n <= 1; n++)
                        {
                            float a = (index + n) * stepAngle;
                            float ca = cos(a);
                            float sa = sin(a);
                            float3 r = float3(ca * p.x + sa * p.z, p.y, -sa * p.x + ca * p.z);
                            r.x -= radius;
                            float d2 = dot(r, r);
                            if (d2 < best)
                            {
                                best = d2;
                                bestPoint = r;
                            }
                        }
                        p = bestPoint;
                    }
                }
                return p;
            }

            float length3(float x, float y, float z)
            {
                return sqrt(x * x + y * y + z * z);
            }

            float smin(float a, float b, float k)
            {
                if (k <= 0.0f) return min(a, b);
                float h = clamp(0.5f + 0.5f * (b - a) / k, 0.0f, 1.0f);
                return b + (a - b) * h - k * h * (1.0f - h);
            }

            float smax(float a, float b, float k)
            {
                return -smin(-a, -b, k);
            }

            float linkDistance(float3 p, float4 prm)
            {
                float le = max(prm.x, 0.0f);
                float qy = p.y - clamp(p.y, -le, le);
                float w = length(float2(p.x, qy));
                return length(float2(w - prm.y, p.z)) - prm.z;
            }

            float onionDistance(float d, float4 prm)
            {
                float x = abs(d);
                float halfThickness = max(prm.x, 0.0f) * 0.5f;
                float period = max(abs(prm.y), 1e-4f);
                int shells = (int)clamp(floor(prm.z + 0.5f), 0.0f, 1000000.0f);
                if (shells > 0 && x > (shells - 0.5f) * period)
                {
                    return x - ((shells - 1) * period + halfThickness);
                }
                float layer = floor(x / period + 0.5f);
                return abs(x - layer * period) - halfThickness;
            }

            float sliceDistance(float d, float3 p, float4 prm)
            {
                float3 normal = prm.xyz;
                float normalLength = length(normal);
                if (normalLength < 1e-6f) return d;
                return max(d, dot(p, normal) / normalLength - prm.w);
            }

            float hash3(int i, int j, int k, int seed)
            {
                uint h = (uint)i * 374761393u + (uint)j * 668265263u + (uint)k * 2147483647u +
                         (uint)seed * 1442695040888963407u;
                h = (h ^ (h >> 13)) * 1274126177u;
                return (float)((h ^ (h >> 16)) & 0xFFFFFFu) / (float)0xFFFFFF;
            }

            float valueNoise(float3 p, int seed)
            {
                int xi = (int)floor(p.x);
                int yi = (int)floor(p.y);
                int zi = (int)floor(p.z);
                float xf = p.x - xi;
                float yf = p.y - yi;
                float zf = p.z - zi;
                float u = xf * xf * (3.0f - 2.0f * xf);
                float v = yf * yf * (3.0f - 2.0f * yf);
                float w = zf * zf * (3.0f - 2.0f * zf);
                float c000 = hash3(xi, yi, zi, seed);
                float c100 = hash3(xi + 1, yi, zi, seed);
                float c010 = hash3(xi, yi + 1, zi, seed);
                float c110 = hash3(xi + 1, yi + 1, zi, seed);
                float c001 = hash3(xi, yi, zi + 1, seed);
                float c101 = hash3(xi + 1, yi, zi + 1, seed);
                float c011 = hash3(xi, yi + 1, zi + 1, seed);
                float c111 = hash3(xi + 1, yi + 1, zi + 1, seed);
                float x00 = lerp(c000, c100, u);
                float x10 = lerp(c010, c110, u);
                float x01 = lerp(c001, c101, u);
                float x11 = lerp(c011, c111, u);
                float y0 = lerp(x00, x10, v);
                float y1 = lerp(x01, x11, v);
                return lerp(y0, y1, w) * 2.0f - 1.0f;
            }

            float primitiveDistance(int op, float3 p, float4 prm)
            {
                if (op == 0x0001)
                {
                    return length(p) - prm.x;
                }
                if (op == 0x0002 || op == 0x0003)
                {
                    float r = op == 0x0003 ? prm.w : 0.0f;
                    float3 q = abs(p) - prm.xyz + r;
                    return length(max(q, 0.0f)) + min(max(q.x, max(q.y, q.z)), 0.0f) - r;
                }
                if (op == 0x0004)
                {
                    float q = length(p.xz) - prm.x;
                    return length(float3(q, p.y, 0.0f)) - prm.y;
                }
                if (op == 0x0005)
                {
                    float dx = abs(length(p.xz)) - prm.x;
                    float dy = abs(p.y) - prm.y;
                    return min(max(dx, dy), 0.0f) + length3(max(dx, 0.0f), max(dy, 0.0f), 0.0f);
                }
                if (op == 0x0006)
                {
                    float y = p.y - clamp(p.y, -prm.y, prm.y);
                    return length3(p.x, y, p.z) - prm.x;
                }
                if (op == 0x0007)
                {
                    float d1 = length3(length(p.xz) + prm.x, p.y - prm.y, 0.0f);
                    float d2 = length3(length(p.xz) - prm.x, p.y + prm.y, 0.0f) - 2.0f * prm.x * prm.y;
                    return min(d1, d2) * 0.7071f;
                }
                if (op == 0x0008)
                {
                    float len = max(length(prm.xyz), 1e-9f);
                    return dot(p, prm.xyz) / len + prm.w;
                }
                if (op == 0x0009)
                {
                    float3 r = max(abs(prm.xyz), float3(1e-6f, 1e-6f, 1e-6f));
                    float k0 = length(p / r);
                    float k1 = max(length(p / (r * r)), 1e-9f);
                    return k0 * (k0 - 1.0f) / k1;
                }
                if (op == 0x000A)
                {
                    float h = prm.x;
                    float m2 = h * h + 0.25f;
                    float x = abs(p.x);
                    float y = p.y;
                    float z = abs(p.z);
                    if (z > x)
                    {
                        float tmp = x;
                        x = z;
                        z = tmp;
                    }
                    x -= 0.5f;
                    z -= 0.5f;
                    float qx = z;
                    float qy = h * y - 0.5f * x;
                    float qz = h * x + 0.5f * y;
                    float s = max(-qx, 0.0f);
                    float t = clamp((qy - 0.5f * z) / (m2 + 0.25f), 0.0f, 1.0f);
                    float a = m2 * (qx + s) * (qx + s) + qy * qy;
                    float b = m2 * (qx + 0.5f * t) * (qx + 0.5f * t) + (qy - m2 * t) * (qy - m2 * t);
                    float d2 = min(qy, -qx * m2 - qy * 0.5f) > 0.0f ? 0.0f : min(a, b);
                    float sgn = max(qz, -y) >= 0.0f ? 1.0f : -1.0f;
                    return sqrt((d2 + qz * qz) / m2) * sgn;
                }
                if (op == 0x000B)
                {
                    float kx = -0.8660254f;
                    float ky = 0.5f;
                    float kz = 0.57735f;
                    float px = abs(p.x);
                    float py = abs(p.y);
                    float dot2 = min(kx * px + ky * py, 0.0f);
                    px -= 2.0f * dot2 * kx;
                    py -= 2.0f * dot2 * ky;
                    px -= clamp(px, -kz * prm.x, kz * prm.x);
                    py -= prm.x;
                    float crossSection = sqrt(px * px + py * py) * (py >= 0.0f ? 1.0f : -1.0f);
                    float height = abs(p.z) - prm.y;
                    return min(max(crossSection, height), 0.0f) +
                           sqrt(max(crossSection, 0.0f) * max(crossSection, 0.0f) +
                                max(height, 0.0f) * max(height, 0.0f));
                }
                if (op == 0x000C)
                {
                    return linkDistance(p, prm);
                }
                return 1e6f;
            }

            float fractalDistance(int op, float3 p, float4 prm)
            {
                if (op == 0x0501)
                {
                    float power = prm.x;
                    int iterations = (int)prm.y;
                    float bailout = max(prm.z, 1.1f);
                    float3 z = p;
                    float dr = 1.0f;
                    float r = 0.0f;
                    [loop]
                    for (int i = 0; i < iterations; i++)
                    {
                        r = length(z);
                        if (r > bailout) break;
                        float safe = max(r, 1e-6f);
                        float theta = acos(clamp(z.z / safe, -1.0f, 1.0f));
                        float phi = atan2(z.y, z.x);
                        float zr = pow(safe, power);
                        dr = pow(safe, power - 1.0f) * power * dr + 1.0f;
                        theta *= power;
                        phi *= power;
                        float st = sin(theta);
                        z = float3(zr * st * cos(phi), zr * st * sin(phi), zr * cos(theta)) + p;
                    }
                    r = length(z);
                    return 0.5f * log(max(r, 1e-6f)) * r / max(dr, 1e-6f);
                }
                if (op == 0x0502)
                {
                    float size = max(prm.x, 0.05f);
                    float hole = max(prm.y, 2.0f);
                    int iterations = (int)prm.z;
                    float3 q = p / size;
                    float3 qb = abs(q) - 1.0f;
                    float d = length(max(qb, 0.0f)) +
                              min(max(qb.x, max(qb.y, qb.z)), 0.0f);
                    float s = 1.0f;
                    [loop]
                    for (int i = 0; i < iterations; i++)
                    {
                        float3 qs = q * s;
                        float3 a = (qs - 2.0f * floor(qs / 2.0f)) - 1.0f;
                        s *= hole;
                        float3 f = abs(1.0f - 3.0f * abs(a));
                        float c = (min(max(f.x, f.y), min(max(f.z, f.x), max(f.y, f.z))) - 1.0f) / s;
                        d = max(d, c);
                    }
                    return d * size;
                }
                // Mandelbox (ported from the reference vectorised evaluator).
                float scale = prm.x;
                float limit = max(prm.z, 0.1f);
                float safeScale = abs(scale) < 1.1f ? -1.5f : scale;
                float minR = clamp(prm.y, 1e-3f, limit);
                int iterations2 = (int)prm.w;
                float limitSq = limit * limit;
                float radiusSq = minR * minR;
                float3 z2 = p;
                float dr2 = 1.0f;
                [loop]
                for (int i = 0; i < iterations2; i++)
                {
                    z2 = clamp(z2, -limit, limit) * 2.0f - z2;
                    float r2 = dot(z2, z2);
                    float factor = r2 < radiusSq ? limitSq / max(radiusSq, 1e-12f)
                                 : (r2 < limitSq ? limitSq / max(r2, 1e-9f) : 1.0f);
                    z2 *= factor;
                    dr2 *= factor;
                    z2 = z2 * safeScale + p;
                    dr2 = dr2 * abs(safeScale) + 1.0f;
                }
                return length(z2) / max(abs(dr2), 1e-6f);
            }

            float2 DsdfField(float3 worldPoint)
            {
                float2 stack[MAX_STACK];
                int sp = 0;
                int count = (int)params1.x;
                [loop]
                for (int n = 0; n < count; n++)
                {
                    PreviewNode node = nodes[n];
                    int op = node.Op;
                    if ((op >= 0x0001 && op <= 0x000C) || (op >= 0x0501 && op <= 0x0503))
                    {
                        float3 local = ApplyChain(worldPoint, node.ChainStart, node.ChainCount);
                        float d = op <= 0x000C ? primitiveDistance(op, local, node.Parameters)
                                               : fractalDistance(op, local, node.Parameters);
                        stack[sp] = float2(d, -1.0f);
                        sp++;
                    }
                    else if (op == 0x0201 || op == 0x0202)
                    {
                        sp--;
                        float2 a = stack[sp - 1];
                        float2 b = stack[sp];
                        float d = op == 0x0201 ? min(a.x, b.x) : smin(a.x, b.x, node.Parameters.x);
                        stack[sp - 1] = float2(d, a.x <= b.x ? a.y : b.y);
                    }
                    else if (op == 0x0203 || op == 0x0204)
                    {
                        sp--;
                        float2 a = stack[sp - 1];
                        float2 b = stack[sp];
                        float d = op == 0x0203 ? max(a.x, -b.x) : smax(a.x, -b.x, node.Parameters.x);
                        stack[sp - 1] = float2(d, a.y);
                    }
                    else if (op == 0x0205 || op == 0x0206)
                    {
                        sp--;
                        float2 a = stack[sp - 1];
                        float2 b = stack[sp];
                        float d = op == 0x0205 ? max(a.x, b.x) : smax(a.x, b.x, node.Parameters.x);
                        // SPEC section 5.4: hard intersection inherits the max-winning
                        // material (ties keep A); smooth intersection stays on A.
                        float m = op == 0x0205 && b.x > a.x ? b.y : a.y;
                        stack[sp - 1] = float2(d, m);
                    }
                    else if (op == 0x0301)
                    {
                        stack[sp - 1].x -= node.Parameters.x;
                    }
                    else if (op == 0x0302)
                    {
                        stack[sp - 1].x = abs(stack[sp - 1].x) - node.Parameters.x;
                    }
                    else if (op == 0x0303)
                    {
                        float3 local = ApplyChain(worldPoint, node.ChainStart, node.ChainCount);
                        float noise = valueNoise(local * node.Parameters.y, (int)node.Parameters.w);
                        stack[sp - 1].x += node.Parameters.x * noise;
                    }
                    else if (op == 0x0306)
                    {
                        stack[sp - 1].x = onionDistance(stack[sp - 1].x, node.Parameters);
                    }
                    else if (op == 0x0307)
                    {
                        float3 local = ApplyChain(worldPoint, node.ChainStart, node.ChainCount);
                        stack[sp - 1].x = sliceDistance(stack[sp - 1].x, local, node.Parameters);
                    }
                    else if (op == 0x0601)
                    {
                        stack[sp - 1].y = node.Parameters.x;
                    }
                }
                return sp > 0 ? stack[0] : float2(1e6f, -1.0f);
            }

            float3 SkyColor(float3 direction)
            {
                float up = saturate(direction.y * 0.5f + 0.5f);
                float3 horizon = float3(0.34f, 0.38f, 0.44f);
                float3 zenith = float3(0.16f, 0.25f, 0.42f);
                float3 sky = lerp(horizon, zenith, up);
                float glow = pow(max(0.0f, dot(direction, sunDirection.xyz)), 48.0f);
                return sky + glow * float3(1.6f, 1.35f, 1.05f);
            }

            float toneMap(float value)
            {
                float mapped = value / (1.0f + max(value, 0.0f));
                return pow(mapped, 1.0f / 2.2f);
            }

            float3 Fresnel(float3 f0, float cosine)
            {
                return f0 + (1.0f - f0) * pow(1.0f - cosine, 5.0f);
            }

            float4 Shade(float3 position, float3 direction, float2 sample)
            {
                float e = 0.0012f;
                float3 normal = normalize(float3(
                    DsdfField(position + float3(e, 0.0f, 0.0f)).x - DsdfField(position - float3(e, 0.0f, 0.0f)).x,
                    DsdfField(position + float3(0.0f, e, 0.0f)).x - DsdfField(position - float3(0.0f, e, 0.0f)).x,
                    DsdfField(position + float3(0.0f, 0.0f, e)).x - DsdfField(position - float3(0.0f, 0.0f, e)).x));

                int materialIndex = (int)round(sample.y);
                float3 albedo = float3(0.66f, 0.72f, 0.78f);
                float metallic = 0.0f;
                float roughness = 0.5f;
                float3 emission = float3(0.0f, 0.0f, 0.0f);
                int materialCount = (int)params1.z;
                if (materialIndex >= 0 && materialIndex < materialCount)
                {
                    PreviewMaterial material = materials[materialIndex];
                    albedo = material.BaseColor.rgb;
                    metallic = saturate(material.Metallic);
                    roughness = clamp(material.Roughness, 0.035f, 1.0f);
                    emission = material.Emission.rgb * material.EmissionStrength;
                }

                float3 view = normalize(-direction);
                float3 light = normalize(sunDirection.xyz);
                float3 halfVector = normalize(view + light);
                float nDotV = max(dot(normal, view), 1e-4f);
                float nDotL = max(dot(normal, light), 0.0f);
                float nDotH = max(dot(normal, halfVector), 0.0f);
                float vDotH = max(dot(view, halfVector), 0.0f);

                float3 f0 = lerp(float3(0.04f, 0.04f, 0.04f), albedo, metallic);
                float alpha = max(roughness * roughness, 0.002f);
                float alphaSq = alpha * alpha;
                float denominator = nDotH * nDotH * (alphaSq - 1.0f) + 1.0f;
                float distribution = alphaSq / (PI * max(denominator * denominator, 1e-6f));
                float k = (roughness + 1.0f) * (roughness + 1.0f) / 8.0f;
                float geometry = (nDotV / (nDotV * (1.0f - k) + k)) *
                                 (nDotL / (nDotL * (1.0f - k) + k));
                float3 fresnel = Fresnel(f0, vDotH);
                float3 specular = fresnel * distribution * geometry / (4.0f * nDotV * nDotL + 1e-4f);
                float3 diffuse = albedo * (1.0f - metallic) / PI;
                float3 direct = (diffuse + specular) * sunRadiance.xyz * nDotL;

                float skyAmount = 0.55f + 0.45f * max(0.0f, normal.y);
                float3 averageSky = float3(0.30f, 0.35f, 0.42f);
                float3 ambientDiffuse = albedo * (1.0f - metallic) * averageSky * skyAmount;

                float3 reflected = direction - normal * (2.0f * dot(direction, normal));
                float3 environment = lerp(SkyColor(reflected), averageSky, roughness);
                float3 fresnelAmbient = Fresnel(f0, nDotV);
                float3 ambientSpecular = environment * fresnelAmbient * (0.35f + 0.65f * (1.0f - roughness));

                float3 color = direct + ambientDiffuse + ambientSpecular + emission;
                return float4(toneMap(color.x), toneMap(color.y), toneMap(color.z), 1.0f);
            }

            [numthreads(8, 8, 1)]
            void Execute(uint3 id : SV_DispatchThreadID)
            {
                int width = (int)params0.x;
                int height = (int)params0.y;
                int2 pixel = int2((int)id.x, (int)id.y);
                if (pixel.x >= width || pixel.y >= height) return;

                float aspect = params0.x / max(params0.y, 1.0f);
                float tanHalfFov = params0.z;
                float2 ndc = float2((pixel.x + 0.5f) / width * 2.0f - 1.0f,
                                    1.0f - (pixel.y + 0.5f) / height * 2.0f);
                float3 direction = normalize(cameraForward.xyz +
                                             cameraRight.xyz * ndc.x * tanHalfFov * aspect +
                                             cameraUp.xyz * ndc.y * tanHalfFov);
                float3 origin = cameraOrigin.xyz;
                float maxDistance = params0.w;
                int maxSteps = (int)params1.w;

                float t = 0.02f;
                float2 sample = float2(1e6f, -1.0f);
                bool hit = false;
                [loop]
                for (int step = 0; step < maxSteps; step++)
                {
                    float3 position = origin + direction * t;
                    sample = DsdfField(position);
                    float epsilon = max(0.0008f, t * 0.0008f);
                    if (sample.x < epsilon)
                    {
                        hit = true;
                        break;
                    }
                    t += max(sample.x * 0.9f, epsilon * 0.35f);
                    if (t > maxDistance) break;
                }

                float4 color;
                if (hit)
                {
                    float3 position = origin + direction * t;
                    color = Shade(position, direction, sample);
                }
                else
                {
                    float gradient = 1.0f - (pixel.y + 0.5f) / height;
                    color = float4(0.065f + gradient * 0.06f, 0.075f + gradient * 0.065f,
                                   0.095f + gradient * 0.08f, 1.0f);
                }
                outputTexture[pixel] = color;
            }
            """;
    }
}
