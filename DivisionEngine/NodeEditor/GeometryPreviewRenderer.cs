//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using DivisionEngine.Dsdf;
using DivisionEngine.Nodes.Sdf;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace DivisionEngine.Editor.ViewModels
{
    /// <summary>Orbit camera used by the Geometry Editor preview pane.</summary>
    public sealed class GeometryPreviewCamera
    {
        /// <summary>Point the camera orbits, in metres.</summary>
        public float3 Target { get; set; }
        /// <summary>Horizontal orbit angle in radians.</summary>
        public float Yaw { get; set; } = 0.55f;
        /// <summary>Vertical orbit angle in radians.</summary>
        public float Pitch { get; set; } = 0.32f;
        /// <summary>Distance from the target in metres.</summary>
        public float Distance { get; set; } = 4.2f;

        /// <summary>Returns an independent copy of the camera.</summary>
        public GeometryPreviewCamera Clone() => new()
        {
            Target = Target,
            Yaw = Yaw,
            Pitch = Pitch,
            Distance = Distance,
        };
    }

    /// <summary>
    /// Software raymarcher shared by the Geometry Editor preview pane and node thumbnail
    /// previews. It renders a DSDF document or a shape closure to BGRA pixels; the editor
    /// wraps the result in an Avalonia bitmap. Keeping the rasteriser in one place means a
    /// node thumbnail and the main preview cannot drift apart.
    /// </summary>
    public static class GeometryPreviewRenderer
    {
        private const float FieldOfView = 0.9f;
        private const float Pi = MathF.PI;
        private static readonly float3 SunDirection = Normalize(new float3(0.35f, 0.8f, 0.55f));
        private static readonly float3 SunRadiance = new(3.1f, 2.9f, 2.6f);
        private static readonly float3 SkyZenith = new(0.16f, 0.25f, 0.42f);
        private static readonly float3 SkyHorizon = new(0.34f, 0.38f, 0.44f);
        private static readonly float3 AverageSky = new(0.30f, 0.35f, 0.42f);

        /// <summary>
        /// Renders a document using its hash-consed evaluator. The evaluator is safe to
        /// call from several threads.
        /// </summary>
        /// <param name="document">Document whose materials drive surface colours.</param>
        /// <param name="evaluator">Compiled evaluator for the document.</param>
        /// <param name="camera">Orbit camera.</param>
        /// <param name="width">Image width in pixels.</param>
        /// <param name="height">Image height in pixels.</param>
        /// <param name="token">Cancellation token.</param>
        /// <param name="fastShape">
        /// Optional shape-closure tree compiled by <see cref="DsdfEvaluator.TryCreateFastShape"/>.
        /// When supplied it avoids the safe evaluator's per-sample dictionary and is the
        /// path the interactive preview uses.
        /// </param>
        /// <returns>BGRA8888 pixels, top row first.</returns>
        public static byte[] RenderDocument(DsdfDocument document, DsdfEvaluator evaluator,
            GeometryPreviewCamera camera, int width, int height, CancellationToken token = default,
            SdfShape? fastShape = null)
        {
            ArgumentNullException.ThrowIfNull(document);
            ArgumentNullException.ThrowIfNull(evaluator);
            ArgumentNullException.ThrowIfNull(camera);
            width = Math.Max(8, width);
            height = Math.Max(8, height);
            byte[] pixels = new byte[width * height * 4];

            float3 eye = CameraPosition(camera);
            float3 forward = Normalize(camera.Target - eye);
            float3 right = Normalize(Cross(forward, new float3(0f, 1f, 0f)));
            float3 up = Cross(right, forward);
            float tanHalfFov = MathF.Tan(FieldOfView * 0.5f);
            float aspect = width / (float)height;
            float maxDistance = MathF.Max(camera.Distance * 3.5f, 8f);

            Parallel.For(0, height, y =>
            {
                if (token.IsCancellationRequested) return;
                for (int x = 0; x < width; x++)
                {
                    // Cancellation is cooperative and silent: never pass the token to
                    // Parallel.For, because the resulting OperationCanceledException is
                    // thrown on a worker thread and shows up as an unhandled debugger
                    // break even when the awaiting preview code catches it.
                    if (token.IsCancellationRequested) return;
                    float u = ((x + 0.5f) / width * 2f - 1f) * aspect * tanHalfFov;
                    float v = (1f - (y + 0.5f) / height * 2f) * tanHalfFov;
                    float3 direction = Normalize(forward + right * u + up * v);

                    bool hit = Raymarch(evaluator, fastShape, eye, direction, maxDistance,
                        out float depth, out DsdfSample sample);
                    float4 color;
                    if (hit)
                    {
                        float3 point = new(eye.x + direction.x * depth, eye.y + direction.y * depth,
                            eye.z + direction.z * depth);
                        color = ShadeSurface(evaluator, fastShape, document, point, direction, sample);
                    }
                    else
                    {
                        color = Background((y + 0.5f) / height);
                    }

                    int index = (y * width + x) * 4;
                    pixels[index + 0] = ToByte(color.z);
                    pixels[index + 1] = ToByte(color.y);
                    pixels[index + 2] = ToByte(color.x);
                    pixels[index + 3] = 255;
                }
            });
            return pixels;
        }

        /// <summary>
        /// Renders a shape closure in the fixed front view used by node thumbnails.
        /// </summary>
        /// <param name="shape">Shape to render.</param>
        /// <param name="width">Image width in pixels.</param>
        /// <param name="height">Image height in pixels.</param>
        /// <param name="token">Cancellation token.</param>
        public static byte[] RenderShape(SdfShape shape, int width, int height,
            CancellationToken token = default)
        {
            ArgumentNullException.ThrowIfNull(shape);
            width = Math.Max(8, width);
            height = Math.Max(8, height);
            byte[] pixels = new byte[width * height * 4];
            float aspect = width / (float)height;
            float3 sun = Normalize(new float3(0.35f, 0.8f, 0.55f));

            Parallel.For(0, height, y =>
            {
                if (token.IsCancellationRequested) return;
                float v = ((y + 0.5f) / height * 2f - 1f) * 1.15f;
                for (int x = 0; x < width; x++)
                {
                    if (token.IsCancellationRequested) return;
                    float u = ((x + 0.5f) / width * 2f - 1f) * 1.15f * aspect;
                    float3 origin = new(u, -v, 3.4f);
                    float3 direction = new(0f, 0f, -1f);
                    float depth = 0f;
                    bool hit = false;
                    for (int step = 0; step < 72; step++)
                    {
                        float3 point = new(origin.x, origin.y, origin.z + direction.z * depth);
                        float distance = shape.Evaluate(point);
                        if (distance < 0.0015f)
                        {
                            hit = true;
                            break;
                        }
                        depth += MathF.Max(distance, 0.002f);
                        if (depth > 7f) break;
                    }

                    float4 color;
                    if (hit)
                    {
                        float3 point = new(origin.x, origin.y, origin.z - depth);
                        float3 normal = shape.Normal(point);
                        float diffuse = MathF.Max(0f, Dot(normal, sun));
                        float rim = MathF.Pow(1f + direction.z, 2f);
                        float ambient = 0.24f + 0.14f * MathF.Max(0f, normal.y);
                        float light = ambient + diffuse * 0.95f;
                        SdfShapeSample sample = shape.Sample(point);
                        color = ScaleColor(sample.Color, light, rim);
                    }
                    else
                    {
                        color = Background(y / (float)height);
                    }

                    int index = (y * width + x) * 4;
                    pixels[index + 0] = ToByte(color.z);
                    pixels[index + 1] = ToByte(color.y);
                    pixels[index + 2] = ToByte(color.x);
                    pixels[index + 3] = 255;
                }
            });
            return pixels;
        }

        private static float4 ScaleColor(float4 baseColor, float light, float rim) => new(
            baseColor.x * light + rim * 0.12f,
            baseColor.y * light + rim * 0.14f,
            baseColor.z * light + rim * 0.18f,
            1f);

        /// <summary>Creates an Avalonia bitmap from BGRA pixels.</summary>
        /// <param name="pixels">BGRA8888 pixels, top row first.</param>
        /// <param name="width">Image width.</param>
        /// <param name="height">Image height.</param>
        public static WriteableBitmap CreateBitmap(byte[] pixels, int width, int height)
        {
            WriteableBitmap bitmap = new(new PixelSize(width, height), new Vector(96, 96),
                PixelFormat.Bgra8888, AlphaFormat.Opaque);
            using ILockedFramebuffer buffer = bitmap.Lock();
            unsafe
            {
                byte* destination = (byte*)buffer.Address;
                int sourceStride = width * 4;
                for (int y = 0; y < height; y++)
                {
                    new ReadOnlySpan<byte>(pixels, y * sourceStride, sourceStride)
                        .CopyTo(new Span<byte>(destination + y * buffer.RowBytes, sourceStride));
                }
            }
            return bitmap;
        }

        private static bool Raymarch(DsdfEvaluator evaluator, SdfShape? fastShape, float3 origin,
            float3 direction, float maxDistance, out float depth, out DsdfSample sample)
        {
            depth = 0.02f;
            sample = default;
            for (int step = 0; step < 128; step++)
            {
                float3 point = new(origin.x + direction.x * depth, origin.y + direction.y * depth,
                    origin.z + direction.z * depth);
                if (fastShape is not null)
                {
                    SdfShapeSample shapeSample = fastShape.Sample(point);
                    sample = new DsdfSample(shapeSample.Distance, shapeSample.Material);
                }
                else
                {
                    sample = evaluator.EvaluateSample(point);
                }
                float epsilon = MathF.Max(0.0008f, depth * 0.0008f);
                if (sample.Distance < epsilon) return true;
                depth += MathF.Max(sample.Distance * 0.9f, epsilon * 0.35f);
                if (depth > maxDistance) break;
            }
            return false;
        }

        /// <summary>
        /// Shades one hit with a compact metallic/roughness BRDF: Lambert diffuse plus a
        /// GGX/Smith/Schlick specular lobe from the sun, a hemispheric sky ambient, a
        /// roughness-blurred environment reflection and additive emission. That is enough
        /// for the material node's metallic, roughness and emission values to read
        /// correctly without pulling in the full renderer.
        /// </summary>
        private static float4 ShadeSurface(DsdfEvaluator evaluator, SdfShape? fastShape,
            DsdfDocument document, float3 point, float3 direction, DsdfSample sample)
        {
            DsdfMaterial? material = sample.Material >= 0 && sample.Material < document.Materials.Count
                ? document.Materials[sample.Material]
                : null;
            float3 albedo = material is null
                ? new float3(0.66f, 0.72f, 0.78f)
                : new float3(material.BaseColor.x, material.BaseColor.y, material.BaseColor.z);
            float metallic = material is null ? 0f : Math.Clamp(material.Metallic, 0f, 1f);
            float roughness = material is null ? 0.5f : Math.Clamp(material.Roughness, 0.035f, 1f);
            float3 emission = material is null
                ? new float3(0f, 0f, 0f)
                : new float3(
                    material.Emission.x * material.EmissionStrength,
                    material.Emission.y * material.EmissionStrength,
                    material.Emission.z * material.EmissionStrength);

            const float e = 0.0012f;
            float DistanceAt(float3 p) => fastShape?.Evaluate(p) ?? evaluator.Evaluate(p);
            float dx = DistanceAt(new float3(point.x + e, point.y, point.z)) -
                       DistanceAt(new float3(point.x - e, point.y, point.z));
            float dy = DistanceAt(new float3(point.x, point.y + e, point.z)) -
                       DistanceAt(new float3(point.x, point.y - e, point.z));
            float dz = DistanceAt(new float3(point.x, point.y, point.z + e)) -
                       DistanceAt(new float3(point.x, point.y, point.z - e));
            float3 normal = Normalize(new float3(dx, dy, dz));
            if (normal.x == 0f && normal.y == 0f && normal.z == 0f) normal = new float3(0f, 1f, 0f);

            float3 view = Normalize(new float3(-direction.x, -direction.y, -direction.z));
            float3 light = SunDirection;
            float3 halfVector = Normalize(new float3(view.x + light.x, view.y + light.y, view.z + light.z));

            float nDotV = MathF.Max(Dot(normal, view), 1e-4f);
            float nDotL = MathF.Max(Dot(normal, light), 0f);
            float nDotH = MathF.Max(Dot(normal, halfVector), 0f);
            float vDotH = MathF.Max(Dot(view, halfVector), 0f);

            float3 f0 = Lerp3(new float3(0.04f, 0.04f, 0.04f), albedo, metallic);

            // GGX distribution, Smith height-correlated visibility, Schlick Fresnel.
            float alpha = MathF.Max(roughness * roughness, 0.002f);
            float alphaSq = alpha * alpha;
            float denominator = nDotH * nDotH * (alphaSq - 1f) + 1f;
            float distribution = alphaSq / (Pi * MathF.Max(denominator * denominator, 1e-6f));
            float k = (roughness + 1f) * (roughness + 1f) / 8f;
            float geometry = (nDotV / (nDotV * (1f - k) + k)) *
                             (nDotL / (nDotL * (1f - k) + k));
            float3 fresnel = FresnelSchlick(f0, vDotH);
            float3 specular = fresnel * (distribution * geometry / (4f * nDotV * nDotL + 1e-4f));

            float3 diffuseColor = new(albedo.x * (1f - metallic), albedo.y * (1f - metallic),
                albedo.z * (1f - metallic));
            float3 direct = new(
                (diffuseColor.x / Pi + specular.x) * SunRadiance.x * nDotL,
                (diffuseColor.y / Pi + specular.y) * SunRadiance.y * nDotL,
                (diffuseColor.z / Pi + specular.z) * SunRadiance.z * nDotL);

            // Sky ambient. Metals get no diffuse ambient; dielectrics keep a soft term.
            float skyAmount = 0.55f + 0.45f * MathF.Max(0f, normal.y);
            float3 ambientDiffuse = new(
                diffuseColor.x * AverageSky.x * skyAmount,
                diffuseColor.y * AverageSky.y * skyAmount,
                diffuseColor.z * AverageSky.z * skyAmount);

            // Environment reflection: bright sky + sun glow, blurred by roughness.
            float3 reflected = new(
                direction.x - normal.x * (2f * Dot(direction, normal)),
                direction.y - normal.y * (2f * Dot(direction, normal)),
                direction.z - normal.z * (2f * Dot(direction, normal)));
            float3 environment = Environment(reflected);
            float3 blurredEnvironment = Lerp3(environment, AverageSky, roughness);
            float3 fresnelAmbient = FresnelSchlick(f0, nDotV);
            float environmentStrength = 0.35f + 0.65f * (1f - roughness);
            float3 ambientSpecular = new(
                blurredEnvironment.x * fresnelAmbient.x * environmentStrength,
                blurredEnvironment.y * fresnelAmbient.y * environmentStrength,
                blurredEnvironment.z * fresnelAmbient.z * environmentStrength);

            float3 color = new(
                direct.x + ambientDiffuse.x + ambientSpecular.x + emission.x,
                direct.y + ambientDiffuse.y + ambientSpecular.y + emission.y,
                direct.z + ambientDiffuse.z + ambientSpecular.z + emission.z);
            return new float4(ToneMap(color.x), ToneMap(color.y), ToneMap(color.z), 1f);
        }

        private static float3 FresnelSchlick(float3 f0, float cosine) => new(
            f0.x + (1f - f0.x) * MathF.Pow(1f - cosine, 5f),
            f0.y + (1f - f0.y) * MathF.Pow(1f - cosine, 5f),
            f0.z + (1f - f0.z) * MathF.Pow(1f - cosine, 5f));

        private static float3 Environment(float3 direction)
        {
            float up = Math.Clamp(direction.y * 0.5f + 0.5f, 0f, 1f);
            float3 sky = Lerp3(SkyHorizon, SkyZenith, up);
            float sunGlow = MathF.Pow(MathF.Max(0f, Dot(direction, SunDirection)), 48f);
            return new float3(
                sky.x + sunGlow * 1.6f,
                sky.y + sunGlow * 1.35f,
                sky.z + sunGlow * 1.05f);
        }

        private static float ToneMap(float value)
        {
            float mapped = value / (1f + MathF.Max(value, 0f));
            return MathF.Pow(mapped, 1f / 2.2f);
        }

        private static float3 Lerp3(float3 a, float3 b, float t) => new(
            a.x + (b.x - a.x) * t,
            a.y + (b.y - a.y) * t,
            a.z + (b.z - a.z) * t);


        private static float4 Background(float v)
        {
            float gradient = 1f - v;
            return new float4(0.065f + gradient * 0.06f, 0.075f + gradient * 0.065f,
                0.095f + gradient * 0.08f, 1f);
        }

        private static float3 CameraPosition(GeometryPreviewCamera camera)
        {
            float cosPitch = MathF.Cos(camera.Pitch);
            return new float3(
                camera.Target.x + camera.Distance * cosPitch * MathF.Sin(camera.Yaw),
                camera.Target.y + camera.Distance * MathF.Sin(camera.Pitch),
                camera.Target.z + camera.Distance * cosPitch * MathF.Cos(camera.Yaw));
        }

        private static float3 Normalize(float3 value)
        {
            float length = MathF.Sqrt(value.x * value.x + value.y * value.y + value.z * value.z);
            return length > 1e-8f ? new float3(value.x / length, value.y / length, value.z / length)
                : new float3(0f, 1f, 0f);
        }

        private static float3 Cross(float3 a, float3 b) => new(
            a.y * b.z - a.z * b.y,
            a.z * b.x - a.x * b.z,
            a.x * b.y - a.y * b.x);

        private static float Dot(float3 a, float3 b) => a.x * b.x + a.y * b.y + a.z * b.z;

        private static byte ToByte(float value) => (byte)Math.Clamp((int)(value * 255f), 0, 255);
    }
}
