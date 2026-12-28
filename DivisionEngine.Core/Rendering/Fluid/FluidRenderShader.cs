//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Graphics;
using DivisionEngine.MathLib;

namespace DivisionEngine.Rendering.Fluid
{
    /// <summary>
    /// Half/full-resolution volumetric fire and smoke trace. Reads the bounded gas fields
    /// through clamped LOD0 hardware trilinear sampling, clips the ray to the opaque scene
    /// depth, integrates emission-absorption with one key light (short self-shadow march),
    /// sky/ambient fill and a fire point light on smoke, and writes RGBA =
    /// (in-scattered radiance, transmittance) for the depth-aware full-res composite.
    /// </summary>
    [Shader]
    public struct FluidRenderShader
    {
        private const float PI = 3.14159265358979f;

        public float width;
        public float height;
        public float traceWidth;
        public float traceHeight;
        public int resolution;
        public float3 camOrigin;
        public float3 camForward;
        public float3 camRight;
        public float3 camUp;
        public float camScreenDist;
        public float aspect;
        public float nearPlane;
        public float farPlane;
        public float3 boxMin;
        public float3 boxSize;
        public float3 sunDir;
        public float3 sunColor;
        public float sunIntensity;
        public float3 ambientColor;
        public float ambientStrength;
        public float3 smokeColor;
        public float3 fireLightColor;
        public float3 fireLightPos;
        public float fireLightRadius;
        public float fireLightIntensity;
        public float extinction;
        public float anisotropy;
        public float shadowStrength;
        public float shadowDistance;
        public float emissionGain;
        public float renderGain;
        public int viewSteps;
        public int shadowSteps;
        public int debugView;
        public int frameIndex;
        public int seed;
        public float time;
        public float detailStrength;
        public float detailScale;
        public float3 fireSourcePos;
        public float fireSourceRadius;
        public float fireSourceHeight;
        public float fireSourceStrength;
        public float fireSourceTemperatureK;
        public float atmosphereExposure;
        public float skyIntensity;
        public int skyType;
        public float3 skyBaseColor;
        public float sunGain;

        [ShaderResource] public Texture2D<float4> depthNormals;
        [ShaderResource] public Texture3D<float4> scalarField;
        [ShaderResource] public Texture3D<float4> velocityField;
        [ShaderResource] public Texture3D<float4> divergenceField;
        [ShaderResource] public Texture3D<float4> detailNoise;
        [ShaderResource] public Texture2D<float4> skyView;
        [ShaderResource] public RWTexture2D<float4> traceOut;

        private float3 VolumeUvw(float3 pos)
        {
            float invN = 1f / (float)resolution;
            return new float3(
                math.clamp((pos.x - boxMin.x) / boxSize.x, 0.5f * invN, 1f - 0.5f * invN),
                math.clamp((pos.y - boxMin.y) / boxSize.y, 0.5f * invN, 1f - 0.5f * invN),
                math.clamp((pos.z - boxMin.z) / boxSize.z, 0.5f * invN, 1f - 0.5f * invN));
        }

        private bool InsideBox(float3 pos)
        {
            return pos.x >= boxMin.x && pos.y >= boxMin.y && pos.z >= boxMin.z &&
                pos.x <= boxMin.x + boxSize.x &&
                pos.y <= boxMin.y + boxSize.y &&
                pos.z <= boxMin.z + boxSize.z;
        }

        private float4 SampleScalar(float3 pos)
        {
            return scalarField.SampleLevel(VolumeUvw(pos), 0f);
        }

        private float3 SampleVelocity(float3 pos)
        {
            return velocityField.SampleLevel(VolumeUvw(pos), 0f).xyz;
        }

        private float SampleDivergence(float3 pos)
        {
            return divergenceField.SampleLevel(VolumeUvw(pos), 0f).x;
        }

        private float3 RayDir(float2 uv)
        {
            return math.normalize(camForward + camRight * (uv.x * aspect * camScreenDist)
                + camUp * (uv.y * camScreenDist));
        }

        private float DepthAtPixel(int2 pixel)
        {
            int2 p = new int2(math.clamp(pixel.x, 0, (int)width - 1), math.clamp(pixel.y, 0, (int)height - 1));
            float4 dn = depthNormals.Load(p);
            float normalLengthSq = math.dot(dn.gba, dn.gba);
            if (normalLengthSq <= 0.01f) return farPlane;
            return dn.r * (farPlane - nearPlane);
        }

        private int2 FullPixelForTracePixel(int2 tracePixel)
        {
            int fx = (int)((tracePixel.x + 0.5f) * width / math.max(traceWidth, 1f));
            int fy = (int)((tracePixel.y + 0.5f) * height / math.max(traceHeight, 1f));
            return new int2(math.clamp(fx, 0, (int)width - 1), math.clamp(fy, 0, (int)height - 1));
        }

        private float Ign(int2 pixel)
        {
            float frame = (float)(frameIndex & 63);
            float s = (float)(seed & 1023);
            float2 p = new float2(pixel.x + frame * 5.588238f + s * 0.371f,
                pixel.y + frame * 2.340177f + s * 0.719f);
            return math.frac(52.9829189f * math.frac(0.06711056f * p.x + 0.00583715f * p.y));
        }

        private float3 Blackbody(float kelvin)
        {
            float t = math.clamp(kelvin, 700f, 4000f) / 100f;
            float r = t <= 66f ? 255f : 329.698727446f * math.pow(t - 60f, -0.1332047592f);
            float g = t <= 66f ? 99.4708025861f * math.log(t) - 161.1195681661f : 288.1221695283f * math.pow(t - 60f, -0.0755148492f);
            float b = t >= 66f ? 255f : (t <= 19f ? 0f : 138.5177312231f * math.log(t - 10f) - 305.0447927307f);
            float3 srgb = new float3(math.saturate(r / 255f), math.saturate(g / 255f), math.saturate(b / 255f));
            float3 linearColor = new float3(srgb.x * srgb.x, srgb.y * srgb.y, srgb.z * srgb.z);
            // Push the hottest core toward a yellow-white soot incandescence instead of
            // saturating at pure orange; the ramp remains driven by temperature.
            float tempNorm = math.saturate((kelvin - 300f) / 1700f);
            float hotMix = math.smoothstep(0.72f, 0.98f, tempNorm) * 0.55f;
            float3 hot = new float3(1f, 0.86f, 0.55f);
            return new float3(math.lerp(linearColor.x, hot.x, hotMix), math.lerp(linearColor.y, hot.y, hotMix), math.lerp(linearColor.z, hot.z, hotMix));
        }

        private float Phase(float cosine, float g)
        {
            float g2 = g * g;
            float denom = math.max(1f + g2 - 2f * g * cosine, 0.0001f);
            return (1f - g2) / (4f * PI * math.pow(denom, 1.5f));
        }

        private const float TAU = 6.28318530718f;
        private const float AtmosphereSkyCalibration = 0.12f;

        private float3 SkyRadiance(float3 dir)
        {
            float3 d = math.normalize(dir + new float3(1e-6f, 1e-6f, 1e-6f));
            if (skyType == 3)
            {
                float y = math.clamp(d.y, -1f, 1f);
                float signY = y >= 0f ? 1f : -1f;
                float v = 0.5f - 0.5f * signY * math.sqrt(math.abs(y));
                float u = math.atan2(d.x, d.z) / TAU + 0.5f;
                float4 s = skyView.SampleLevel(new float2(u, v), 0f);
                return s.rgb * (sunColor * (sunIntensity * atmosphereExposure * AtmosphereSkyCalibration));
            }
            return skyBaseColor * skyIntensity;
        }

        /// <summary>Hemisphere ambient approximation from the same sky LUT that shades the scene.</summary>
        private float3 SkyAmbient(float3 sunDirection)
        {
            float3 up = SkyRadiance(new float3(0f, 1f, 0f));
            float3 horizon = SkyRadiance(math.normalize(new float3(sunDirection.x, 0.32f, sunDirection.z)
                + new float3(1e-5f, 1e-5f, 1e-5f)));
            return (up * 0.65f + horizon * 0.35f) * 0.5f;
        }

        /// <summary>
        /// Emitter-shaped volumetric flame: a swaying teardrop with smooth noise-eroded
        /// tongues. It supplies sub-grid flame shape and flicker on top of the simulated
        /// temperature/fuel field, while smoke transport and buoyancy remain simulated.
        /// </summary>
        private float FlameLobe(float3 q, float offsetX, float offsetZ, float heightScale, float widthScale,
            float phase, float lean, float tongue)
        {
            float radius = math.max(fireSourceRadius * 0.85f, 0.02f);
            float height = math.max(fireSourceHeight * heightScale, 0.14f);
            float yn = q.y / height;
            float vertical = math.smoothstep(-0.42f, 0.0f, yn) * (1f - math.smoothstep(0.52f, 1.04f, yn));
            if (vertical <= 0.001f) return 0f;
            float t = math.saturate((yn + 0.32f) / 1.36f);
            float lift = t;
            float sway = math.sin(yn * 3.3f - time * 1.8f + phase) * radius * 0.65f
                + math.sin(yn * 5.7f + time * 2.4f + phase * 2.1f) * radius * 0.22f;
            float axisX = offsetX * (1f + 0.9f * lift) + sway * lean;
            float axisZ = offsetZ * (1f + 0.7f * lift)
                + math.cos(yn * 2.7f - time * 1.3f + phase * 1.4f) * radius * 0.35f * lean;
            float dx = q.x - axisX;
            float dz = q.z - axisZ;
            float radial = math.sqrt(dx * dx + dz * dz);
            float waist = 0.55f + 0.5f * math.sin(t * PI);
            float width = radius * widthScale * waist * (1f - 0.88f * t) + 0.012f;
            float rn = radial / width;
            float body = math.saturate(1f - rn * rn);
            float carve = math.lerp(1f, tongue, math.smoothstep(0.4f, 0.95f, t));
            float baseFade = math.saturate((yn + 0.42f) / 0.3f);
            return body * vertical * (0.52f + 0.48f * carve) * (0.62f + 0.38f * baseFade);
        }

        /// <summary>
        /// Emitter-shaped volumetric flame: three swaying, noise-eroded tongues rooted at
        /// the active fire source. It supplies sub-grid flame shape and flicker on top of the
        /// simulated temperature/fuel field, while smoke transport and buoyancy stay simulated.
        /// </summary>
        private float AnalyticFlame(float3 pos)
        {
            if (fireSourceStrength <= 0.001f) return 0f;
            float3 q = pos - fireSourcePos;
            float radius = math.max(fireSourceRadius * 0.85f, 0.02f);
            float height = math.max(fireSourceHeight, 0.15f);
            float3 tongueUvw = new float3(q.x / (radius * 2.4f) + time * 0.34f,
                q.y / (height * 0.82f) - time * 1.65f,
                q.z / (radius * 2.4f) + time * 0.22f);
            float4 tn = detailNoise.SampleLevel(tongueUvw, 0f);
            float cellValue = tn.g * 0.58f + tn.b * 0.52f;
            float tongue = math.saturate((cellValue - 0.52f) * 3.2f);
            float l0 = FlameLobe(q, 0f, 0f, 1.0f, 0.62f, 0.0f, 1.0f, tongue);
            float l1 = FlameLobe(q, -radius * 0.42f, radius * 0.16f, 0.72f, 0.44f, 2.1f, 0.8f, tongue);
            float l2 = FlameLobe(q, radius * 0.44f, -radius * 0.2f, 0.84f, 0.46f, 4.3f, 0.9f, tongue);
            return math.saturate(math.max(l0, math.max(l1, l2))) * fireSourceStrength;
        }

        private float SunTransmittance(float3 pos)
        {
            if (shadowStrength <= 0f || shadowSteps <= 0) return 1f;
            int taps = math.max(shadowSteps, 1);
            float stepLength = shadowDistance / (float)taps;
            float tau = 0f;
            for (int i = 0; i < 16; i++)
            {
                if (i >= taps) break;
                float t = (i + 0.5f) * stepLength;
                float3 p = pos + sunDir * t;
                if (InsideBox(p))
                {
                    float4 sc = SampleScalar(p);
                    tau += math.max(sc.x, 0f) * extinction * stepLength;
                }
            }
            return math.exp(-tau * shadowStrength);
        }

        private float SceneDepthLimit(int2 tracePixel)
        {
            int2 full = FullPixelForTracePixel(tracePixel);
            return math.min(DepthAtPixel(full), farPlane);
        }

        private bool ClipToBox(float3 origin, float3 dir, out float tMin, out float tMax)
        {
            float invX = 1f / (math.abs(dir.x) > 0.000001f ? dir.x : (dir.x >= 0f ? 0.000001f : -0.000001f));
            float invY = 1f / (math.abs(dir.y) > 0.000001f ? dir.y : (dir.y >= 0f ? 0.000001f : -0.000001f));
            float invZ = 1f / (math.abs(dir.z) > 0.000001f ? dir.z : (dir.z >= 0f ? 0.000001f : -0.000001f));
            float tx0 = (boxMin.x - origin.x) * invX;
            float tx1 = (boxMin.x + boxSize.x - origin.x) * invX;
            float ty0 = (boxMin.y - origin.y) * invY;
            float ty1 = (boxMin.y + boxSize.y - origin.y) * invY;
            float tz0 = (boxMin.z - origin.z) * invZ;
            float tz1 = (boxMin.z + boxSize.z - origin.z) * invZ;
            float xLo = math.min(tx0, tx1);
            float xHi = math.max(tx0, tx1);
            float yLo = math.min(ty0, ty1);
            float yHi = math.max(ty0, ty1);
            float zLo = math.min(tz0, tz1);
            float zHi = math.max(tz0, tz1);
            tMin = math.max(xLo, math.max(yLo, math.max(zLo, 0f)));
            tMax = math.min(xHi, math.min(yHi, zHi));
            return tMax > tMin;
        }

        private float3 DebugColor(int2 pixel, float3 rayDir, float tStart, float tEnd, float stepLength,
            float jitter, out bool hit)
        {
            int mode = debugView;
            float accumDensity = 0f;
            float accumHeat = 0f;
            float accumFuel = 0f;
            float accumSpeed = 0f;
            float accumFlame = 0f;
            float accumEmission = 0f;
            float accumDivergence = 0f;
            float transmittance = 1f;
            hit = tEnd > tStart;
            if (!hit) return new float3(0.015f, 0.018f, 0.025f);
            float t = tStart + stepLength * jitter;
            for (int i = 0; i < 64; i++)
            {
                if (i >= viewSteps) break;
                if (t >= tEnd) break;
                float ds = math.min(stepLength, tEnd - t);
                if (ds <= 0f) break;
                float3 pos = camOrigin + rayDir * t;
                float4 sc = SampleScalar(pos);
                float density = math.max(sc.x, 0f);
                float heat = math.saturate(sc.y);
                float tempK = 300f + heat * 1700f;
                accumDensity = math.max(accumDensity, density);
                accumHeat = math.max(accumHeat, heat);
                accumFuel = math.max(accumFuel, math.saturate(sc.z));
                accumFlame = math.max(accumFlame, math.saturate(sc.w));
                if (mode == 4)
                {
                    float3 v = SampleVelocity(pos);
                    accumSpeed = math.max(accumSpeed, math.length(v));
                }
                else if (mode == 5)
                {
                    float analytic = AnalyticFlame(pos);
                    float fire = fireSourceStrength > 0.001f
                        ? math.max(analytic, math.saturate(sc.w) * 0.2f)
                        : math.saturate(sc.w);
                    float fireTemp = 300f + 1700f * math.saturate(math.max(heat, analytic));
                    float3 bb = Blackbody(fireTemp) * fire;
                    accumEmission = math.max(accumEmission, bb.x);
                }
                else if (mode == 6 || mode == 7)
                {
                    transmittance *= math.exp(-density * extinction * ds);
                }
                else if (mode == 8)
                {
                    accumDivergence = math.max(accumDivergence, math.abs(SampleDivergence(pos)));
                }
                t += stepLength;
            }

            if (mode == 1)
            {
                float v = math.saturate(accumDensity * 0.65f);
                return new float3(v, v * 0.95f, v * 0.9f);
            }
            if (mode == 2)
            {
                float h = math.saturate(accumHeat);
                return new float3(math.saturate(h * 2.2f), math.saturate(h * 1.7f - 0.35f), math.saturate(h * 1.8f - 1.25f));
            }
            if (mode == 3)
            {
                float v = math.saturate(accumFuel);
                return new float3(v, v * 0.85f, 0f);
            }
            if (mode == 4)
            {
                float v = math.saturate(accumSpeed / 6f);
                return new float3(v * 0.35f, v * 0.8f, v);
            }
            if (mode == 5)
            {
                float e = math.saturate(accumEmission * math.max(emissionGain, 0.25f) * 0.35f);
                return new float3(e, e * 0.5f, e * 0.18f);
            }
            if (mode == 6)
            {
                float v = math.saturate(1f - transmittance);
                return new float3(v, v * 0.95f, v * 0.9f);
            }
            if (mode == 7)
            {
                float frac = math.saturate((float)viewSteps / 64f);
                return new float3(0.12f + frac * 0.2f, 0.35f + frac * 0.4f, 0.75f + frac * 0.25f);
            }
            if (mode == 8)
            {
                float v = math.saturate(accumDivergence * 0.5f);
                return new float3(v, v * 0.25f, v * 0.25f);
            }
            return new float3(0f, 0f, 0f);
        }

        [Kernel(8, 8, 1)]
        public void Execute(uint3 id)
        {
            int2 pixel = new int2((int)id.x, (int)id.y);
            int2 traceSize = new int2((int)traceWidth, (int)traceHeight);
            if (pixel.x >= traceSize.x || pixel.y >= traceSize.y) return;

            float2 uv = ((new float2(pixel.x + 0.5f, pixel.y + 0.5f)) / new float2(traceWidth, traceHeight)) * 2f - 1f;
            float3 rayDir = RayDir(uv);
            float tStart = 0f;
            float tEnd = 0f;
            bool intersects = ClipToBox(camOrigin, rayDir, out tStart, out tEnd);
            float sceneDepth = SceneDepthLimit(pixel);
            tEnd = math.min(tEnd, sceneDepth);
            intersects = intersects && tEnd > tStart + 0.0001f;
            float span = intersects ? (tEnd - tStart) : 0f;
            float stepLength = span / math.max(viewSteps, 1);
            float jitter = Ign(pixel);

            if (debugView != 0)
            {
                bool hit = false;
                float3 debug = DebugColor(pixel, rayDir, tStart, math.max(tEnd, tStart), stepLength, jitter, out hit);
                if (!intersects) debug = new float3(0.015f, 0.018f, 0.025f);
                traceOut[pixel] = new float4(debug, 1f);
                return;
            }

            if (!intersects)
            {
                traceOut[pixel] = new float4(0f, 0f, 0f, 1f);
                return;
            }

            float3 radiance = new float3(0f);
            float transmittance = 1f;
            float t = tStart + stepLength * jitter;
            float3 sunRadiance = sunColor * (sunIntensity * sunGain);
            float3 ambient = (skyType == 3 ? SkyAmbient(sunDir) : ambientColor) * ambientStrength;

            for (int i = 0; i < 64; i++)
            {
                if (i >= viewSteps) break;
                if (t >= tEnd) break;
                float ds = math.min(stepLength, tEnd - t);
                if (ds <= 0f) break;
                float3 pos = camOrigin + rayDir * t;
                float4 scalar = SampleScalar(pos);
                float smoke = math.max(scalar.x, 0f);
                float heat = math.saturate(scalar.y);
                float simFlame = math.saturate(scalar.w);
                float analytic = AnalyticFlame(pos);
                float fire = fireSourceStrength > 0.001f
                    ? math.max(analytic, simFlame * 0.2f)
                    : simFlame;
                float smokeSigma = smoke * extinction;
                float flameSigma = fire * extinction * 0.16f;
                float sigmaT = smokeSigma + flameSigma;
                if (sigmaT > 0.00001f)
                {
                    // sigmaT is recomputed below after the world-space detail modulation.
                    float sunTrans = SunTransmittance(pos);
                    float phase = Phase(math.dot(rayDir, sunDir), anisotropy);
                    float3 direct = sunRadiance * (sunTrans * phase);
                    float3 fireLight = new float3(0f);
                    if (fireLightIntensity > 0f)
                    {
                        float3 delta = fireLightPos - pos;
                        float d2 = math.dot(delta, delta);
                        float radius = math.max(fireLightRadius, 0.05f);
                        float attenuation = 1f / (1f + d2 / (radius * radius));
                        attenuation *= attenuation;
                        fireLight = fireLightColor * (fireLightIntensity * attenuation);
                    }
                    float3 lighting = direct + ambient + fireLight;
                    float detail = 1f;
                    if (detailStrength > 0.001f)
                    {
                        float3 noiseUvw = new float3(pos.x / detailScale + time * 0.05f,
                            pos.y / detailScale - time * 0.03f,
                            pos.z / detailScale + time * 0.04f);
                        float4 noise = detailNoise.SampleLevel(noiseUvw, 0f);
                        float nval = math.saturate(noise.x * 1.35f - noise.y * 0.55f);
                        detail = math.lerp(1f - detailStrength, 1f + detailStrength * 1.5f, nval);
                    }
                    float detailedSmokeSigma = smokeSigma * detail;
                    // Flames are luminous soot, not a scattering smoke screen: thin the smoke
                    // extinction inside the analytic flame so the core stays readable, while
                    // the smoke plume above the flame remains fully simulated and self-shadowed.
                    float flameClear = math.saturate(analytic * 2.4f);
                    detailedSmokeSigma *= 1f - 0.86f * flameClear;
                    sigmaT = detailedSmokeSigma + flameSigma;
                    float3 scatter = smokeColor * (detailedSmokeSigma * lighting);
                    float3 emission = new float3(0f);
                    if (fire > 0.001f && emissionGain > 0f)
                    {
                        float fireHeat = math.saturate(math.max(heat, analytic * 0.92f));
                        float3 bb = Blackbody(300f + fireHeat * 1700f);
                        float intensity = math.pow(fire, 1.15f) * (0.4f + 0.6f * fireHeat) * (1f + 0.35f * analytic);
                        emission = bb * (emissionGain * intensity);
                    }
                    radiance += (scatter + emission) * (transmittance * ds);
                    transmittance *= math.exp(-sigmaT * ds);
                    if (transmittance < 0.015f)
                    {
                        transmittance = 0f;
                        break;
                    }
                }
                t += stepLength;
            }

            if (!(math.abs(radiance.x) < 1e30f) || !(math.abs(radiance.y) < 1e30f) || !(math.abs(radiance.z) < 1e30f))
                radiance = new float3(0f);
            traceOut[pixel] = new float4(radiance * renderGain, math.saturate(transmittance));
        }
    }
}
