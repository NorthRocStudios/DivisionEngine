//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Graphics;
using DivisionEngine.MathLib;

namespace DivisionEngine.Rendering.AntiAliasing
{
    /// <summary>
    /// Temporal anti-aliasing resolve: reprojects the previous accumulated frame through the
    /// camera, rejects it where the surface behind the pixel changed, clips it to the
    /// current frame's local colour range and blends the two.
    /// </summary>
    /// <remarks>
    /// <para>
    /// TAA replaces supersampling over time: the primary ray is jittered a fraction of a
    /// pixel every frame (see <see cref="TaaJitter"/>) and this pass folds the result into a
    /// history buffer, so a static camera converges on a much finer sampling of each pixel
    /// than one frame can afford. The reference implementation is the Karis SIGGRAPH 2014
    /// course "High-Quality Temporal Supersampling", which contributes the subpixel jitter,
    /// the YCoCg neighbourhood variance clipping and the Catmull-Rom history filter, plus
    /// Salvi's "An Excursion in Temporal Supersampling" (SIGGRAPH 2016) for the clipping
    /// and history-filtering details.
    /// </para>
    /// <para>
    /// There is no velocity buffer in this engine, and the raymarcher does not produce one:
    /// rebuilding the velocity from what the G-buffer already has is exact for a static
    /// scene, which is what the engine renders. The current pixel's ray is reconstructed
    /// from <see cref="depthNormals"/> (x is the ray length divided by the depth range) and
    /// projected into the previous frame's camera basis. <see cref="primaryPosition"/> would
    /// save the reconstruction, but the SDF pass only writes it when the exact path runs and
    /// it is stale for half of the pixels under checkerboard rendering, whereas depth is
    /// always valid where a pixel was shaded. Animated SDF objects therefore ghost for a few
    /// frames; the neighbourhood clip is what bounds it, exactly as in every TAA without
    /// motion vectors.
    /// </para>
    /// <para>
    /// History is stored un-sharpened in <see cref="historyOutput"/>: sharpening the stored
    /// result would feed the sharpening back into the next frame and compound it. The
    /// display copy in <see cref="outputTexture"/> is what the sharpen pass (if any) reads.
    /// </para>
    /// </remarks>
    [Shader]
    public struct TaaResolveShader
    {
        /// <summary>Frame width in pixels.</summary>
        public float width;

        /// <summary>Frame height in pixels.</summary>
        public float height;

        /// <summary>Width / height.</summary>
        public float aspect;

        /// <summary>Camera screen distance (1 / tan(fovY / 2)).</summary>
        public float camScreenDist;

        /// <summary>Near clip plane.</summary>
        public float nearPlane;

        /// <summary>Far clip plane.</summary>
        public float farPlane;

        /// <summary>Current camera position.</summary>
        public float3 cameraPosition;

        /// <summary>Current camera forward axis.</summary>
        public float3 cameraForward;

        /// <summary>Current camera right axis.</summary>
        public float3 cameraRight;

        /// <summary>Current camera up axis.</summary>
        public float3 cameraUp;

        /// <summary>Previous frame's aspect ratio.</summary>
        public float prevAspect;

        /// <summary>Previous frame's camera screen distance.</summary>
        public float prevCamScreenDist;

        /// <summary>Previous frame's near clip plane.</summary>
        public float prevNearPlane;

        /// <summary>Previous frame's far clip plane.</summary>
        public float prevFarPlane;

        /// <summary>Previous camera position.</summary>
        public float3 prevCameraPosition;

        /// <summary>Previous camera forward axis.</summary>
        public float3 prevCameraForward;

        /// <summary>Previous camera right axis.</summary>
        public float3 prevCameraRight;

        /// <summary>Previous camera up axis.</summary>
        public float3 prevCameraUp;

        /// <summary>Subpixel jitter the SDF pass applied to the primary rays this frame, in pixels.</summary>
        public float2 jitter;

        /// <summary>1 when the history textures hold a frame rendered with the same camera.</summary>
        public int historyValid;

        /// <summary>1 when the SDF pass rendered only half of the pixels this frame.</summary>
        public int checkerboard;

        /// <summary>Checkerboard phase the SDF pass rendered this frame.</summary>
        public int framePass;

        /// <summary>Weight given to the accumulated history, in [0.5, 0.99].</summary>
        public float historyWeight;

        /// <summary>History clip width in local standard deviations.</summary>
        public float clampScale;

        /// <summary>Relative depth change that rejects a history sample.</summary>
        public float depthTolerance;

        /// <summary>Minimum normal dot product for accepting a history sample.</summary>
        public float normalTolerance;

        /// <summary>How strongly screen-space motion lowers the history weight, in [0, 1].</summary>
        public float motionAdaptation;

        /// <summary>Debug view: 0 = final image, 1 = motion/history validity, 2 = history weight.</summary>
        public int debug;

        /// <summary>Current frame's colour, before temporal accumulation.</summary>
        [ShaderResource] public Texture2D<float4> colorTexture;

        /// <summary>Previous frame's accumulated colour.</summary>
        [ShaderResource] public Texture2D<float4> historyTexture;

        /// <summary>Current depth (r) and world normals (gba).</summary>
        [ShaderResource] public Texture2D<float4> depthNormals;

        /// <summary>Previous frame's depth (r) and world normals (gba).</summary>
        [ShaderResource] public Texture2D<float4> prevDepthNormals;

        /// <summary>Resolved colour for the display chain.</summary>
        [ShaderResource] public RWTexture2D<float4> outputTexture;

        /// <summary>Resolved colour for the next frame's history (never sharpened).</summary>
        [ShaderResource] public RWTexture2D<float4> historyOutput;

        /// <summary>Screen-space motion, in pixels, at which the history weight is fully relaxed.</summary>
        private const float MotionFullPixels = 8f;

        /// <summary>Current-frame weight a moving pixel is allowed to reach.</summary>
        private const float MaxCurrentWeight = 0.5f;

        /// <summary>
        /// Current-frame weight a pixel with a failed surface test is raised to. Enough to
        /// track the change quickly, not so much that the accumulation stops.
        /// </summary>
        private const float SoftRejectCurrentWeight = 0.5f;

        /// <summary>Smallest relative depth used as a divisor when validating history.</summary>
        private const float DepthEpsilon = 0.001f;

        /// <summary>Smallest variance the history clip box may have.</summary>
        private const float ClipVarianceFloor = 1e-5f;

        private static bool IsFinite(float value)
        {
            // NaN and infinity both compare false against a finite bound, so one comparison
            // covers both without the self-comparison idiom the other shaders use.
            return math.abs(value) < 1e30f;
        }

        private static bool IsFinite(float3 value)
        {
            return IsFinite(value.x) && IsFinite(value.y) && IsFinite(value.z);
        }

        private static float3 Sanitize(float3 value)
        {
            if (!IsFinite(value)) return new float3(0f);
            return value;
        }

        /// <summary>
        /// RGB to YCoCg. The clip below runs in this space because it decorrelates
        /// luminance from chroma, so a bright edge does not widen the chroma box (or the
        /// other way round) the way an RGB box would.
        /// </summary>
        private static float3 ToYCoCg(float3 color)
        {
            return new float3(
                0.25f * color.x + 0.5f * color.y + 0.25f * color.z,
                0.5f * color.x - 0.5f * color.z,
                -0.25f * color.x + 0.5f * color.y - 0.25f * color.z);
        }

        /// <summary>YCoCg to RGB.</summary>
        private static float3 FromYCoCg(float3 color)
        {
            return new float3(
                color.x + color.y - color.z,
                color.x + color.z,
                color.x - color.y - color.z);
        }

        private int2 ClampPixel(int2 pixel)
        {
            int maxX = (int)width - 1;
            int maxY = (int)height - 1;
            if (pixel.x < 0) pixel.x = 0;
            else if (pixel.x > maxX) pixel.x = maxX;
            if (pixel.y < 0) pixel.y = 0;
            else if (pixel.y > maxY) pixel.y = maxY;
            return pixel;
        }

        private float3 LoadCurrent(int2 pixel)
        {
            return Sanitize(colorTexture[ClampPixel(pixel)].rgb);
        }

        private float4 LoadHistory(int2 pixel)
        {
            return historyTexture[ClampPixel(pixel)];
        }

        /// <summary>
        /// Catmull-Rom weights for the four taps around a fractional position
        /// <paramref name="t"/> in [0, 1). The taps sit at offsets -1, 0, 1 and 2 from the
        /// cell base, and the four weights sum to 1.
        /// </summary>
        private static float4 CatmullRomWeights(float t)
        {
            float t2 = t * t;
            float t3 = t2 * t;
            return new float4(
                -0.5f * t + t2 - 0.5f * t3,
                1f - 2.5f * t2 + 1.5f * t3,
                0.5f * t + 2f * t2 - 1.5f * t3,
                -0.5f * t2 + 0.5f * t3);
        }

        /// <summary>
        /// Bicubic (Catmull-Rom) history fetch, 16 clamped point samples. The reference
        /// fetches this with a bilinear sampler and Salvi's five-tap optimisation; without
        /// a sampler the exact separable 4x4 form is cheaper than four manual bilinear
        /// fetches and has no reconstructed-coverage edge cases. A cubic filter recovers
        /// more detail from the history than bilinear, which is what keeps a resolved image
        /// from looking soft (Salvi, SIGGRAPH 2016).
        /// </summary>
        private float3 SampleHistory(float2 position)
        {
            float2 basePosition = math.floor(position - 0.5f) + 0.5f;
            float2 f = position - basePosition;
            int2 basePixel = new int2((int)basePosition.x, (int)basePosition.y);
            float4 wx = CatmullRomWeights(math.saturate(f.x));
            float4 wy = CatmullRomWeights(math.saturate(f.y));

            // Clamping happens per tap: a history lookup that runs off the edge of the
            // frame is only accepted when the reprojection itself was on screen, so the
            // clamped taps agree with each other.
            float3 row0 = LoadHistory(basePixel + new int2(-1, -1)).rgb * wx.x
                        + LoadHistory(basePixel + new int2(0, -1)).rgb * wx.y
                        + LoadHistory(basePixel + new int2(1, -1)).rgb * wx.z
                        + LoadHistory(basePixel + new int2(2, -1)).rgb * wx.w;
            float3 row1 = LoadHistory(basePixel + new int2(-1, 0)).rgb * wx.x
                        + LoadHistory(basePixel + new int2(0, 0)).rgb * wx.y
                        + LoadHistory(basePixel + new int2(1, 0)).rgb * wx.z
                        + LoadHistory(basePixel + new int2(2, 0)).rgb * wx.w;
            float3 row2 = LoadHistory(basePixel + new int2(-1, 1)).rgb * wx.x
                        + LoadHistory(basePixel + new int2(0, 1)).rgb * wx.y
                        + LoadHistory(basePixel + new int2(1, 1)).rgb * wx.z
                        + LoadHistory(basePixel + new int2(2, 1)).rgb * wx.w;
            float3 row3 = LoadHistory(basePixel + new int2(-1, 2)).rgb * wx.x
                        + LoadHistory(basePixel + new int2(0, 2)).rgb * wx.y
                        + LoadHistory(basePixel + new int2(1, 2)).rgb * wx.z
                        + LoadHistory(basePixel + new int2(2, 2)).rgb * wx.w;

            float3 history = row0 * wy.x + row1 * wy.y + row2 * wy.z + row3 * wy.w;
            return Sanitize(history);
        }

        /// <summary>
        /// Local colour bounds of the current frame around <paramref name="pixel"/>, as a
        /// mean and a half-width in YCoCg. This is Karis' variance clipping: the 3x3
        /// neighbourhood is summarised by its mean and standard deviation on each axis, and
        /// the history is later pulled back into mean +/- gamma * sigma.
        /// </summary>
        private void ComputeNeighbourhood(int2 pixel, out float3 mean, out float3 extent)
        {
            float3 sum = new float3(0f);
            float3 sumSquares = new float3(0f);
            for (int dy = -1; dy <= 1; dy++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    float3 ycocg = ToYCoCg(LoadCurrent(pixel + new int2(dx, dy)));
                    sum += ycocg;
                    sumSquares += ycocg * ycocg;
                }
            }

            mean = sum * (1f / 9f);
            float3 variance = sumSquares * (1f / 9f) - mean * mean;
            variance = math.max(variance, new float3(ClipVarianceFloor));
            extent = math.sqrt(variance) * math.max(clampScale, 0.05f);
        }

        /// <summary>Resolves one texel per thread.</summary>
        [Kernel(8, 8, 1)]
        public void Execute(uint3 id)
        {
            int2 pixel = new int2((int)id.x, (int)id.y);
            if (pixel.x >= (int)width || pixel.y >= (int)height) return;

            // Checkerboard rendering refreshes only half of the pixels each frame. A pixel
            // that was not shaded has no depth or colour for this frame, so its resolved
            // result is carried forward untouched instead of being built from stale inputs.
            if (checkerboard == 1)
            {
                int expectedParity = framePass ^ (pixel.y & 1);
                if ((pixel.x & 1) != expectedParity)
                {
                    float4 carried = historyValid == 1 ? historyTexture[pixel] : colorTexture[pixel];
                    float4 safe = new float4(Sanitize(carried.rgb), 1f);
                    outputTexture[pixel] = safe;
                    historyOutput[pixel] = safe;
                    return;
                }
            }

            float3 current = Sanitize(colorTexture[pixel].rgb);
            float2 resolution = new float2(width, height);

            // Reconstruct the world position this pixel sampled. The primary ray was
            // jittered, so the pixel centre alone does not describe it.
            float2 pixelCentre = new float2(pixel.x + 0.5f, pixel.y + 0.5f);
            float2 samplePosition = pixelCentre + jitter;
            float2 viewPosition = (samplePosition / resolution) * 2f - 1f;
            float3 rayDirection = math.normalize(cameraForward
                + cameraRight * (viewPosition.x * aspect * camScreenDist)
                + cameraUp * (viewPosition.y * camScreenDist));
            float4 gbuffer = depthNormals[pixel];
            float rayLength = gbuffer.x * (farPlane - nearPlane);
            float3 worldPosition = cameraPosition + rayDirection * rayLength;
            float3 normal = gbuffer.yzw;

            // Project it into the previous frame. The history is a per-pixel estimate of the
            // pixel's own footprint, so the lookup has to be in unjittered pixel space: the
            // projection carries this frame's jitter (the ray really was cast through
            // samplePosition), so subtract it again. For a static camera that lands exactly
            // on the source pixel, which is what lets a still frame converge instead of
            // being re-filtered through a fractional history offset every frame.
            float3 relative = worldPosition - prevCameraPosition;
            float prevDepth = math.dot(relative, prevCameraForward);
            float2 historyPosition = new float2(0f);
            float2 velocity = new float2(0f);
            bool onScreen = false;
            // Only the near plane bounds the test. A pixel with no surface (sky) sits at the
            // far plane, where the forward depth is exactly farPlane at the centre of the
            // screen; an upper bound there would reject the one place the sky most needs
            // accumulating. A point beyond the far plane still reprojects consistently
            // because both frames use the same far plane.
            if (prevDepth > prevNearPlane)
            {
                float2 prevView = new float2(
                    math.dot(relative, prevCameraRight) / (prevDepth * prevAspect * prevCamScreenDist),
                    math.dot(relative, prevCameraUp) / (prevDepth * prevCamScreenDist));
                historyPosition = (prevView * 0.5f + 0.5f) * resolution - jitter;
                // Velocity is measured in unjittered pixel space: a still frame has no
                // motion, and the motion-adaptive blend below does not react to the jitter.
                velocity = historyPosition - pixelCentre;
                onScreen = historyPosition.x >= 0f && historyPosition.x <= width &&
                           historyPosition.y >= 0f && historyPosition.y <= height;
            }

            // Surface validation: the previous frame must have seen the same surface behind
            // this pixel. Depth is compared as a ray length (the value the SDF pass stores),
            // not as a forward depth, so off-centre pixels are not rejected wholesale; the
            // normal is compared too, which catches silhouettes that depth alone misses.
            // RejectionReason doubles as the motion debug view: 0 accepted, 1 outside the
            // previous depth range, 2 off screen, 3 depth mismatch, 4 normal mismatch.
            int rejectionReason = 0;
            if (historyValid == 0) rejectionReason = 1;
            else if (!onScreen) rejectionReason = 2;
            if (rejectionReason == 0)
            {
                int2 prevPixel = ClampPixel(new int2(
                    (int)historyPosition.x, (int)historyPosition.y));
                float4 previousGbuffer = prevDepthNormals[prevPixel];
                float previousLength = previousGbuffer.x * (prevFarPlane - prevNearPlane);
                float currentLength = math.length(relative);
                float depthError = math.abs(previousLength - currentLength) /
                    math.max(currentLength, DepthEpsilon);
                // The SDF pass leaves the normal at zero for a pixel that hit nothing (the
                // sky), so a zero normal is "no surface here" rather than "a surface at a
                // right angle": the normal test has to be skipped, not failed.
                bool normalAvailable = math.dot(normal, normal) > 1e-6f &&
                    math.dot(previousGbuffer.yzw, previousGbuffer.yzw) > 1e-6f;
                float normalDot = normalAvailable ? math.dot(normal, previousGbuffer.yzw) : 1f;
                if (depthError >= depthTolerance) rejectionReason = 3;
                else if (normalDot <= normalTolerance) rejectionReason = 4;
            }

            // Reasons 1 and 2 mean there is no history to read at all, so the pixel starts
            // over. Reasons 3 and 4 mean there is history but the surface behind the pixel
            // moved, and that is not proof the history is wrong: at a silhouette the subpixel
            // jitter legitimately moves the sample between two surfaces, so the depth and the
            // normal change every frame even though the history is fine. Those pixels get a
            // heavy current-frame weight instead of a reset, which keeps the neighbourhood
            // clip (below) as the thing that bounds stale content while still accumulating
            // across the silhouette.
            bool canReproject = rejectionReason != 1 && rejectionReason != 2;

            float currentWeight = 1f - math.clamp(historyWeight, 0f, 0.99f);
            if (canReproject)
            {
                // Faster screen-space motion trusts the history less, so lag does not smear
                // a moving edge. The current-frame weight never exceeds MaxCurrentWeight
                // this way even during a fast pan.
                float motion = math.saturate(math.length(velocity) / MotionFullPixels);
                float relaxed = math.max(currentWeight, MaxCurrentWeight);
                currentWeight = math.lerp(currentWeight,
                    relaxed, motion * math.saturate(motionAdaptation));
                if (rejectionReason != 0) currentWeight = math.max(currentWeight, SoftRejectCurrentWeight);
            }
            else
            {
                currentWeight = 1f;
            }

            float3 resolved = current;
            if (canReproject)
            {
                float3 history = SampleHistory(historyPosition);

                // Clip the history into what the current frame's neighbourhood allows. This
                // is the pass's ghosting guard: content that is no longer there cannot leave
                // a trail, because the clip pulls it back toward what the current frame sees.
                ComputeNeighbourhood(pixel, out float3 mean, out float3 extent);
                float3 historyYCoCg = ToYCoCg(history);
                historyYCoCg = math.min(math.max(historyYCoCg, mean - extent), mean + extent);
                history = FromYCoCg(historyYCoCg);

                resolved = math.lerp(history, current, currentWeight);
            }

            resolved = Sanitize(resolved);

            // The debug views change only what is displayed; the history keeps accumulating
            // so a capture taken with a debug view on can still be followed by a normal one.
            historyOutput[pixel] = new float4(resolved, 1f);
            if (debug == 1)
            {
                // Red/green carry the reprojection offset; blue is the rejection reason:
                // 0 = accepted, 0.25 = no history/outside the previous depth range,
                // 0.5 = off screen, 0.75 = depth mismatch, 1 = normal mismatch.
                outputTexture[pixel] = new float4(
                    0.5f + velocity.x / 16f,
                    0.5f + velocity.y / 16f,
                    rejectionReason * 0.25f,
                    1f);
                return;
            }

            if (debug == 2)
            {
                // How much of this pixel is history: black is a fresh pixel, white is a
                // fully trusted accumulation.
                float visibility = canReproject ? 1f - currentWeight : 0f;
                outputTexture[pixel] = new float4(visibility, visibility, visibility, 1f);
                return;
            }

            outputTexture[pixel] = new float4(resolved, 1f);
        }
    }
}
