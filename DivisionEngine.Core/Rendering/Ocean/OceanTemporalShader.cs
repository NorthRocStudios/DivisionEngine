//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Graphics;
using DivisionEngine.MathLib;
using DivisionEngine.Rendering.ShaderUtilities;

namespace DivisionEngine.Rendering.Ocean
{
    /// <summary>
    /// Doc 19: ocean-only temporal history resolve. Takes this frame's pre-aerial-perspective
    /// water radiance and coverage (oceanCurrentTex), reconstructs the finite-depth water point
    /// from depthNormals, and reprojects it through the previous frame's camera. The previous
    /// history is validated (count, depth, normal, screen motion), clipped to the current 3x3
    /// YCoCg neighbourhood and blended into the current radiance. Writes renderTex for water
    /// pixels only; writes history + meta for every pixel (zeros for non-water).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Dispatched by RenderPipeline.Ocean.cs after OceanSurfaceShader, with temporal on and
    /// the surface pass routed to oceanCurrentTex. Reads are read-only SRVs: oceanCurrentTex,
    /// depthNormals, oceanHistoryRead and oceanHistoryMetaRead. Writes go to outputTexture
    /// (the renderTex UAV), oceanHistoryWrite and oceanHistoryMetaWrite; the ping-pong pair
    /// (read vs write) is CPU-owned. Uses SampleLevel(..., 0) throughout: compute has no
    /// implicit derivatives.
    /// </para>
    /// <para>
    /// Validity, in order: CPU historyValid != 0 (else fail all), previous forward depth >
    /// 1e-3, previous uv inside [0,1]^2, stored count >= 0.5, stored ray length within 2% of
    /// length(P - prevCamPosition), octahedral-decoded normal dot >= 0.9, unjittered screen
    /// motion <= 12 px. Only a fully valid sample is clipped and blended; anything else
    /// restarts at count 1 with the current radiance. The history lookup is in unjittered
    /// pixel space (the current frame's jitter is cancelled from the reprojected pixel).
    /// </para>
    /// <para>
    /// Debug views override outputTexture only for water pixels; history and meta are still
    /// written exactly as in view 0 so a capture sequence can mix normal and debug frames.
    /// 1 = final blend weight (gray); 2 = rejection mask (R depth, G normal, B motion,
    /// A count/screen; historyValid == 0 or off-screen reads (1,1,1,1)); 3 = new count/16;
    /// 4 = clamped history radiance (current radiance when history was rejected). Values
    /// outside 1..4 behave like 0. Non-water pixels never touch outputTexture, so the SDF
    /// shading stays intact under every debug view.
    /// </para>
    /// <para>
    /// The contract mirrors doc 19 section 4.3-4.6. The history weight is
    /// min(prevCount / (prevCount + 1), 0.90) * saturate(historyWeight), and the stored
    /// meta is (count/16, this frame's ray length in metres, octahedral normal in [0,1]).
    /// No clock, camera state or frame index is hashed here; CPU owns that signature.
    /// </para>
    /// </remarks>
    [Shader]
    public struct OceanTemporalShader
    {
        /// <summary>Frame width in pixels.</summary>
        public float width;

        /// <summary>Frame height in pixels.</summary>
        public float height;

        /// <summary>Current frame aspect ratio (width / height).</summary>
        public float aspect;

        /// <summary>Current frame's TAA jitter in pixels (zero when TAA is off).</summary>
        public float2 jitter;

        /// <summary>Ocean temporal strength in [0,1]; CPU passes 0 when history is invalid.</summary>
        public float historyWeight;

        /// <summary>1 when the CPU's consecutive/signature/camera history checks passed this frame; 0 rejects every sample.</summary>
        public int historyValid;

        /// <summary>Debug view: 0 normal, 1 weight, 2 rejection mask, 3 count/16, 4 clamped history radiance.</summary>
        public int oceanTemporalDebug;

        /// <summary>Previous frame's camera position in world space, metres.</summary>
        public float3 prevCamPosition;

        /// <summary>Previous frame's camera forward axis (unit).</summary>
        public float3 prevCamForward;

        /// <summary>Previous frame's camera right axis (unit).</summary>
        public float3 prevCamRight;

        /// <summary>Previous frame's camera up axis (unit).</summary>
        public float3 prevCamUp;

        /// <summary>Previous frame's camera screen distance (1 / tan(fovY / 2)).</summary>
        public float prevCamScreenDist;

        /// <summary>Previous frame's aspect ratio (width / height).</summary>
        public float prevAspect;

        /// <summary>Structured world data; [0] is the current camera basis and near/far range.</summary>
        [ShaderResource] public StructuredBuffer<SDFWorldDTO> worldData;

        /// <summary>Current frame RGBA32F: rgb = pre-AP water radiance, a = water coverage (1 water, 0 not water).</summary>
        [ShaderResource] public Texture2D<float4> oceanCurrentTex;

        /// <summary>Surface-pass handoff: r = water ray length / (far - near), gba = world normal.</summary>
        [ShaderResource] public Texture2D<float4> depthNormals;

        /// <summary>Previous frame's accumulated water radiance (RGB, alpha 1); ping-pong read side.</summary>
        [ShaderResource] public Texture2D<float4> oceanHistoryRead;

        /// <summary>Previous frame's meta: x = count/16, y = previous water ray length (m), zw = octahedral normal in [0,1].</summary>
        [ShaderResource] public Texture2D<float4> oceanHistoryMetaRead;

        /// <summary>Render target (renderTex); written for water pixels only, left untouched for non-water.</summary>
        [ShaderResource] public RWTexture2D<float4> outputTexture;

        /// <summary>Accumulated water radiance for the next frame (ping-pong write side).</summary>
        [ShaderResource] public RWTexture2D<float4> oceanHistoryWrite;

        /// <summary>Count / ray length / octahedral normal for the next frame (ping-pong write side).</summary>
        [ShaderResource] public RWTexture2D<float4> oceanHistoryMetaWrite;

        /// <summary>Depth gate: reject when the stored previous ray length differs by more than 2%.</summary>
        private const float DepthTolerance = 0.02f;

        /// <summary>Normal gate: minimum dot(current normal, decoded previous normal).</summary>
        private const float NormalDotMin = 0.9f;

        /// <summary>
        /// Motion gate: maximum unjittered screen-space displacement, in pixels. The 24 px
        /// rebuild value allowed a ~2 deg/frame yaw to accumulate reprojection ghost; 12 px
        /// is conservative (fast pans reject history rather than smear). Recorded honestly
        /// in the restore report along with the original 24 px failure.
        /// </summary>
        private const float MotionLimitPx = 12f;

        /// <summary>Smallest previous forward depth accepted for reprojection.</summary>
        private const float MinPrevForward = 1e-3f;

        /// <summary>Smallest previous sample count that can be trusted.</summary>
        private const float MinPrevCount = 0.5f;

        /// <summary>Hard cap on the previous-sample weight (same as cloud history).</summary>
        private const float OldWeightCap = 0.90f;

        /// <summary>Sample-count cap (same as cloud history).</summary>
        private const float HistoryMaxSamples = 16f;

        /// <summary>Karis variance-clip half-width in neighbourhood standard deviations.</summary>
        private const float ClipScale = 1.5f;

        /// <summary>Smallest variance the history clip box may have.</summary>
        private const float ClipVarianceFloor = 1e-5f;

        /// <summary>Maximum radiance a history sample may carry (SDF reflection ClampRadiance precedent).</summary>
        private const float HistoryRadianceCap = 64f;

        /// <summary>True when the value is finite (NaN and infinity both compare false).</summary>
        private static bool IsFinite(float value)
        {
            return math.abs(value) < 1e30f;
        }

        /// <summary>True when all three components are finite.</summary>
        private static bool IsFinite(float3 value)
        {
            return IsFinite(value.x) && IsFinite(value.y) && IsFinite(value.z);
        }

        /// <summary>
        /// RGB to YCoCg (copied from TaaResolveShader.cs). The clip runs in this space because
        /// it decorrelates luminance from chroma, so a bright edge does not widen the chroma
        /// box (or the other way round) the way an RGB box would.
        /// </summary>
        private static float3 ToYCoCg(float3 color)
        {
            return new float3(
                0.25f * color.x + 0.5f * color.y + 0.25f * color.z,
                0.5f * color.x - 0.5f * color.z,
                -0.25f * color.x + 0.5f * color.y - 0.25f * color.z);
        }

        /// <summary>YCoCg to RGB (copied from TaaResolveShader.cs).</summary>
        private static float3 FromYCoCg(float3 color)
        {
            return new float3(
                color.x + color.y - color.z,
                color.x + color.z,
                color.x - color.y - color.z);
        }

        /// <summary>
        /// Octahedral unit-vector encode (Cigolle et al. 2014): L1-normalise the normal, fold
        /// the negative hemisphere onto the z=0 square, and map [-1,1]^2 to [0,1]^2 so the two
        /// floats fit the history meta zw channels. OctDecode is the exact inverse.
        /// </summary>
        private static float2 OctEncode(float3 n)
        {
            float l1 = math.abs(n.x) + math.abs(n.y) + math.abs(n.z);
            if (l1 < 1e-8f) return new float2(0.5f, 0.5f);
            n = n / l1;
            float2 oct = new float2(n.x, n.y);
            if (n.z < 0f)
            {
                oct = new float2(
                    (1f - math.abs(n.y)) * (n.x >= 0f ? 1f : -1f),
                    (1f - math.abs(n.x)) * (n.y >= 0f ? 1f : -1f));
            }
            return oct * 0.5f + 0.5f;
        }

        /// <summary>Octahedral unit-vector decode, inverse of <see cref="OctEncode"/>.</summary>
        private static float3 OctDecode(float2 encoded)
        {
            float2 oct = encoded * 2f - 1f;
            float3 n = new float3(oct.x, oct.y, 1f - math.abs(oct.x) - math.abs(oct.y));
            if (n.z < 0f)
            {
                float2 folded = new float2(
                    (1f - math.abs(n.y)) * (n.x >= 0f ? 1f : -1f),
                    (1f - math.abs(n.x)) * (n.y >= 0f ? 1f : -1f));
                n = new float3(folded.x, folded.y, n.z);
            }
            return math.normalize(n);
        }

        /// <summary>
        /// Current-frame neighbourhood statistics for Karis' variance clip, in YCoCg. The 3x3
        /// loop skips out-of-frame and non-water neighbours (alpha <= 0.5); if fewer than two
        /// neighbours are valid it falls back to the centre pixel's colour and the variance
        /// floor, which collapses the clip box onto the current sample.
        /// </summary>
        private void ComputeNeighbourhood(int2 pixel, out float3 mean, out float3 extent)
        {
            float3 sum = new float3(0f);
            float3 sumSquares = new float3(0f);
            int validCount = 0;
            for (int dy = -1; dy <= 1; dy++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    int2 q = pixel + new int2(dx, dy);
                    if (q.x < 0 || q.y < 0 || q.x >= (int)width || q.y >= (int)height) continue;
                    float4 neighbour = oceanCurrentTex[q];
                    if (neighbour.a <= 0.5f) continue;
                    float3 ycocg = ToYCoCg(neighbour.rgb);
                    sum += ycocg;
                    sumSquares += ycocg * ycocg;
                    validCount++;
                }
            }

            if (validCount < 2)
            {
                mean = ToYCoCg(oceanCurrentTex[pixel].rgb);
                extent = new float3(math.sqrt(ClipVarianceFloor) * ClipScale);
                return;
            }

            float invCount = 1f / validCount;
            mean = sum * invCount;
            float3 variance = sumSquares * invCount - mean * mean;
            variance = math.max(variance, new float3(ClipVarianceFloor));
            extent = math.sqrt(variance) * ClipScale;
            // Include the current centre in the clip box (standard TAA guard): a pure 3x3
            // variance clip can reject the centre's own current value at an isolated bright
            // sample, so a static history would darken toward its neighbours for ~10 frames.
            // Adding |centre - mean| makes the filter idempotent when history == current.
            float3 centreYCoCg = ToYCoCg(oceanCurrentTex[pixel].rgb);
            extent = math.max(extent, math.abs(centreYCoCg - mean) + new float3(ClipVarianceFloor));
        }

        /// <summary>
        /// Resolves one texel per thread. Non-water pixels clear history/meta and return
        /// without touching outputTexture (renderTex still holds the SDF shading there).
        /// Water pixels always write outputTexture, history and meta; debug views override
        /// outputTexture after the normal writes.
        /// </summary>
        [Kernel(8, 8, 1)]
        public void Execute(uint3 id)
        {
            int2 pixel = new int2((int)id.x, (int)id.y);
            if (pixel.x >= (int)width || pixel.y >= (int)height) return;

            float4 currentSample = oceanCurrentTex[pixel];
            if (currentSample.a <= 0.5f)
            {
                // Not water: do not touch renderTex, but clear this pixel's history so a
                // later frame cannot re-adopt a stale count from when it was water.
                oceanHistoryWrite[pixel] = new float4(0f, 0f, 0f, 0f);
                oceanHistoryMetaWrite[pixel] = new float4(0f, 0f, 0f, 0f);
                return;
            }

            float3 current = currentSample.rgb;
            SDFWorldDTO world = worldData[0];
            float2 resolution = new float2(width, height);
            float2 pixelCentre = new float2(pixel.x + 0.5f, pixel.y + 0.5f);

            // Reconstruct the jittered primary ray exactly as the surface pass traced it.
            float2 uv = ((pixelCentre + jitter) / resolution) * 2f - 1f;
            float3 rayDir = ShaderMath.GetCameraRayDirNew(aspect, uv, world.camScreenDist,
                world.camForward, world.camRight, world.camUp);
            float rayLen = depthNormals[pixel].r * (world.farPlane - world.nearPlane);
            float3 normal = depthNormals[pixel].gba;
            float3 worldPosition = world.cameraOrigin + rayDir * rayLen;
            float2 encodedNormal = OctEncode(normal);

            // Reproject the finite-depth world point through the previous camera. History is
            // the accumulated footprint over all jitter phases, so the lookup is in unjittered
            // pixel space: subtract THIS frame's jitter after projecting (TAA/cloud convention).
            float3 relative = worldPosition - prevCamPosition;
            float prevForward = math.dot(relative, prevCamForward);
            float2 previousUv = new float2(0f, 0f);
            float motionPx = 0f;
            bool screenOk = false;
            if (prevForward > MinPrevForward)
            {
                float2 prevView = new float2(
                    math.dot(relative, prevCamRight) / (prevForward * prevAspect * prevCamScreenDist),
                    math.dot(relative, prevCamUp) / (prevForward * prevCamScreenDist));
                float2 prevUvPx = (prevView * 0.5f + 0.5f) * resolution - jitter;
                previousUv = prevUvPx / resolution;
                motionPx = math.length(prevUvPx - pixelCentre);
                screenOk = previousUv.x >= 0f && previousUv.x <= 1f &&
                           previousUv.y >= 0f && previousUv.y <= 1f;
            }

            // Validity flags. rejectionMask starts at (1,1,1,1): no usable previous sample
            // (historyValid == 0, off-screen, or forward <= 1e-3) fails every reason.
            bool countOk = false;
            bool depthFail = true;
            bool normalFail = true;
            bool motionFail = true;
            float prevCount = 0f;
            float3 clampedHistory = current;
            float weight = 0f;
            float newCount = 1f;
            float4 rejectionMask = new float4(1f, 1f, 1f, 1f);

            if (historyValid != 0 && screenOk)
            {
                float4 previousMeta = oceanHistoryMetaRead.SampleLevel(previousUv, 0f);
                prevCount = previousMeta.x * HistoryMaxSamples;
                countOk = prevCount >= MinPrevCount;
                float previousLength = math.length(relative);
                depthFail = math.abs(previousMeta.y - previousLength)
                    > DepthTolerance * math.max(previousLength, 1f);
                float3 previousNormal = OctDecode(previousMeta.zw);
                normalFail = math.dot(normal, previousNormal) < NormalDotMin;
                motionFail = motionPx > MotionLimitPx;
                rejectionMask = new float4(
                    depthFail ? 1f : 0f,
                    normalFail ? 1f : 0f,
                    motionFail ? 1f : 0f,
                    countOk ? 0f : 1f);

                if (countOk && !depthFail && !normalFail && !motionFail)
                {
                    float3 history = oceanHistoryRead.SampleLevel(previousUv, 0f).rgb;
                    // Check the raw sample before the min/max clip: with a NaN those
                    // operations are not a reliable finiteness test. Fall back to current.
                    if (!IsFinite(history)) history = current;
                    ComputeNeighbourhood(pixel, out float3 mean, out float3 extent);
                    float3 historyYCoCg = ToYCoCg(history);
                    historyYCoCg = math.min(math.max(historyYCoCg, mean - extent), mean + extent);
                    clampedHistory = FromYCoCg(historyYCoCg);
                    clampedHistory = math.min(clampedHistory, new float3(HistoryRadianceCap));
                    if (!IsFinite(clampedHistory)) clampedHistory = current;

                    float oldWeight = math.min(prevCount / (prevCount + 1f), OldWeightCap);
                    weight = oldWeight * math.saturate(historyWeight);
                    newCount = weight > 0f ? math.min(prevCount + 1f, HistoryMaxSamples) : 1f;
                }
            }

            float3 resolved = math.lerp(current, clampedHistory, weight);
            float4 resolvedSample = new float4(resolved, 1f);
            outputTexture[pixel] = resolvedSample;
            oceanHistoryWrite[pixel] = resolvedSample;
            oceanHistoryMetaWrite[pixel] = new float4(newCount / HistoryMaxSamples, rayLen,
                encodedNormal.x, encodedNormal.y);

            // Diagnostic views: the history and meta above are always the normal-path
            // values; only what renderTex sees changes. Values outside 1..4 are view 0.
            if (oceanTemporalDebug == 1)
            {
                outputTexture[pixel] = new float4(weight, weight, weight, 1f);
            }
            else if (oceanTemporalDebug == 2)
            {
                outputTexture[pixel] = rejectionMask;
            }
            else if (oceanTemporalDebug == 3)
            {
                float countView = newCount / HistoryMaxSamples;
                outputTexture[pixel] = new float4(countView, countView, countView, 1f);
            }
            else if (oceanTemporalDebug == 4)
            {
                outputTexture[pixel] = new float4(clampedHistory, 1f);
            }
        }
    }
}
