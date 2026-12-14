//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// Ported from the MIT-licensed SMAA reference implementation, Copyright (c) 2013
// Jorge Jimenez et al. See THIRD_PARTY_NOTICES.md.
//
using DivisionEngine.Graphics;
using DivisionEngine.MathLib;

namespace DivisionEngine.Rendering.AntiAliasing
{
    /// <summary>
    /// SMAA pass 2: classifies the pattern each edge belongs to (diagonal, L, U, Z or S),
    /// searches for both ends of the line and reads the coverage areas for that pattern
    /// out of the precomputed area texture.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Port of the blending-weight calculation from "SMAA: Enhanced Subpixel
    /// Morphological Antialiasing" (Jimenez et al., 2012).</para>
    /// <para>
    /// The reference implementation relies on a clamp-addressed linear sampler for two
    /// things: the quarter-texel gathers that fetch four edge flags per access, and the
    /// area/search lookups. DivisionCompute does not bind sampler states, so those reads
    /// are reproduced explicitly: <c>SampleEdge</c> is a manual bilinear fetch over
    /// clamped <c>Load</c>s, and the area/search tables are point-exact lookups at texel
    /// centres. The arithmetic and the texel coordinates are kept identical to the
    /// reference so the precomputed tables stay valid.
    /// </para>
    /// </remarks>
    [Shader]
    public struct SMAAWeightShader
    {
        /// <summary>Frame width in pixels.</summary>
        public int width;

        /// <summary>Frame height in pixels.</summary>
        public int height;

        /// <summary>Maximum search steps along horizontal/vertical lines (two pixels per step).</summary>
        public int maxSearchSteps;

        /// <summary>Maximum search steps along diagonals (one pixel per step).</summary>
        public int maxSearchStepsDiag;

        /// <summary>Corner rounding strength in percent (0 keeps corners fully sharp).</summary>
        public int cornerRounding;

        /// <summary>Non-zero to detect and reconstruct diagonal patterns.</summary>
        public int diagonalDetection;

        /// <summary>Edge texture from the first pass: R = west edge, G = north edge.</summary>
        [ShaderResource] public Texture2D<float4> edgeTexture;

        /// <summary>Precomputed pattern coverage areas (R/G).</summary>
        [ShaderResource] public Texture2D<float4> areaTexture;

        /// <summary>Precomputed last-step search distances (R).</summary>
        [ShaderResource] public Texture2D<float4> searchTexture;

        /// <summary>Blend weights: RG = north edge, BA = west edge.</summary>
        [ShaderResource] public RWTexture2D<float4> blendTexture;

        /// <summary>Area texture dimensions, matching <see cref="SMAALut"/>.</summary>
        private const int AREATEX_WIDTH = 160;
        private const int AREATEX_HEIGHT = 560;
        private const float AREATEX_MAX_DISTANCE = 16f;
        private const float AREATEX_MAX_DISTANCE_DIAG = 20f;
        private const float AREATEX_SUBTEX_SIZE = 1f / 7f;

        /// <summary>Search texture dimensions (the packed 64x16 crop, not the 66x33 source).</summary>
        private const float SEARCHTEX_WIDTH = 66f;
        private const float SEARCHTEX_HEIGHT = 33f;
        private const float SEARCHTEX_PACKED_WIDTH = 64f;
        private const float SEARCHTEX_PACKED_HEIGHT = 16f;

        private float4 LoadEdge(int2 pixel)
        {
            if (pixel.x < 0) pixel.x = 0;
            else if (pixel.x >= width) pixel.x = width - 1;
            if (pixel.y < 0) pixel.y = 0;
            else if (pixel.y >= height) pixel.y = height - 1;
            return edgeTexture.Load(pixel);
        }

        private float4 LoadArea(int2 pixel)
        {
            if (pixel.x < 0) pixel.x = 0;
            else if (pixel.x >= AREATEX_WIDTH) pixel.x = AREATEX_WIDTH - 1;
            if (pixel.y < 0) pixel.y = 0;
            else if (pixel.y >= AREATEX_HEIGHT) pixel.y = AREATEX_HEIGHT - 1;
            return areaTexture.Load(pixel);
        }

        private float4 LoadSearch(int2 pixel)
        {
            if (pixel.x < 0) pixel.x = 0;
            else if (pixel.x >= (int)SEARCHTEX_PACKED_WIDTH) pixel.x = (int)SEARCHTEX_PACKED_WIDTH - 1;
            if (pixel.y < 0) pixel.y = 0;
            else if (pixel.y >= (int)SEARCHTEX_PACKED_HEIGHT) pixel.y = (int)SEARCHTEX_PACKED_HEIGHT - 1;
            return searchTexture.Load(pixel);
        }

        /// <summary>
        /// Manual bilinear fetch of the edge texture. Positions are in texel space with
        /// pixel centres at <c>i + 0.5</c>, which is what the reference's UV offsets
        /// become after multiplying by the frame size.
        /// </summary>
        private float4 SampleEdge(float2 position)
        {
            float2 texel = new float2(position.x - 0.5f, position.y - 0.5f);
            int x0 = (int)math.floor(texel.x);
            int y0 = (int)math.floor(texel.y);
            float fx = texel.x - (float)x0;
            float fy = texel.y - (float)y0;

            float4 c00 = LoadEdge(new int2(x0, y0));
            float4 c10 = LoadEdge(new int2(x0 + 1, y0));
            float4 c01 = LoadEdge(new int2(x0, y0 + 1));
            float4 c11 = LoadEdge(new int2(x0 + 1, y0 + 1));

            float4 top = math.lerp(c00, c10, fx);
            float4 bottom = math.lerp(c01, c11, fx);
            return math.lerp(top, bottom, fy);
        }

        private float4 SampleArea(float2 position)
        {
            float2 texel = new float2(position.x - 0.5f, position.y - 0.5f);
            int x0 = (int)math.floor(texel.x);
            int y0 = (int)math.floor(texel.y);
            float fx = texel.x - (float)x0;
            float fy = texel.y - (float)y0;

            float4 c00 = LoadArea(new int2(x0, y0));
            float4 c10 = LoadArea(new int2(x0 + 1, y0));
            float4 c01 = LoadArea(new int2(x0, y0 + 1));
            float4 c11 = LoadArea(new int2(x0 + 1, y0 + 1));

            float4 top = math.lerp(c00, c10, fx);
            float4 bottom = math.lerp(c01, c11, fx);
            return math.lerp(top, bottom, fy);
        }

        private float4 SampleSearch(float2 position)
        {
            float2 texel = new float2(position.x - 0.5f, position.y - 0.5f);
            int x0 = (int)math.floor(texel.x);
            int y0 = (int)math.floor(texel.y);
            float fx = texel.x - (float)x0;
            float fy = texel.y - (float)y0;

            float4 c00 = LoadSearch(new int2(x0, y0));
            float4 c10 = LoadSearch(new int2(x0 + 1, y0));
            float4 c01 = LoadSearch(new int2(x0, y0 + 1));
            float4 c11 = LoadSearch(new int2(x0 + 1, y0 + 1));

            float4 top = math.lerp(c00, c10, fx);
            float4 bottom = math.lerp(c01, c11, fx);
            return math.lerp(top, bottom, fy);
        }

        /// <summary>
        /// Decodes two binary values from a bilinear access that straddles an edge
        /// boundary, matching the reference's <c>SMAA_DECODE_DIAG_BILINEAR_ACCESS</c>.
        /// </summary>
        private static float2 DecodeDiagBilinearAccess(float2 e)
        {
            float r = e.x * math.abs(5f * e.x - 3.75f);
            return new float2(math.round(r), math.round(e.y));
        }

        private static float4 DecodeDiagBilinearAccess4(float4 e)
        {
            float r = e.x * math.abs(5f * e.x - 3.75f);
            float b = e.z * math.abs(5f * e.z - 3.75f);
            return new float4(math.round(r), math.round(e.y), math.round(b), math.round(e.w));
        }

        /// <summary>Last-step distance encoded in the search texture.</summary>
        private float SearchLength(float2 e, float offset)
        {
            float2 scale = new float2(
                SEARCHTEX_WIDTH * 0.5f,
                -SEARCHTEX_HEIGHT);
            float2 bias = new float2(
                SEARCHTEX_WIDTH * offset,
                SEARCHTEX_HEIGHT);

            scale = new float2(scale.x - 1f, scale.y + 1f);
            bias = new float2(bias.x + 0.5f, bias.y - 0.5f);
            scale = new float2(scale.x / SEARCHTEX_PACKED_WIDTH, scale.y / SEARCHTEX_PACKED_HEIGHT);
            bias = new float2(bias.x / SEARCHTEX_PACKED_WIDTH, bias.y / SEARCHTEX_PACKED_HEIGHT);

            float2 uv = new float2(
                scale.x * e.x + bias.x,
                scale.y * e.y + bias.y);
            float4 tap = SampleSearch(new float2(uv.x * SEARCHTEX_PACKED_WIDTH, uv.y * SEARCHTEX_PACKED_HEIGHT));
            return tap.x;
        }

        /// <summary>Walks left along a horizontal line until it ends or a crossing edge appears.</summary>
        private float SearchXLeft(int2 pixel, float end)
        {
            float x = pixel.x + 0.5f - 0.25f;
            float y = pixel.y + 0.5f - 0.125f;
            float2 e = new float2(0f, 1f);

            while (x > end && e.y > 0.8281f && e.x == 0f)
            {
                float4 tap = SampleEdge(new float2(x, y));
                e = new float2(tap.x, tap.y);
                x = x - 2f;
            }

            float offset = 3.25f - (255f / 127f) * SearchLength(e, 0f);
            return x + offset;
        }

        /// <summary>Walks right along a horizontal line until it ends or a crossing edge appears.</summary>
        private float SearchXRight(int2 pixel, float end)
        {
            float x = pixel.x + 0.5f + 1.25f;
            float y = pixel.y + 0.5f - 0.125f;
            float2 e = new float2(0f, 1f);

            while (x < end && e.y > 0.8281f && e.x == 0f)
            {
                float4 tap = SampleEdge(new float2(x, y));
                e = new float2(tap.x, tap.y);
                x = x + 2f;
            }

            float offset = 3.25f - (255f / 127f) * SearchLength(e, 0.5f);
            return x - offset;
        }

        /// <summary>Walks up along a vertical line until it ends or a crossing edge appears.</summary>
        private float SearchYUp(int2 pixel, float end)
        {
            float x = pixel.x + 0.5f - 0.125f;
            float y = pixel.y + 0.5f - 0.25f;
            float2 e = new float2(1f, 0f);

            while (y > end && e.x > 0.8281f && e.y == 0f)
            {
                float4 tap = SampleEdge(new float2(x, y));
                e = new float2(tap.x, tap.y);
                y = y - 2f;
            }

            float offset = 3.25f - (255f / 127f) * SearchLength(new float2(e.y, e.x), 0f);
            return y + offset;
        }

        /// <summary>Walks down along a vertical line until it ends or a crossing edge appears.</summary>
        private float SearchYDown(int2 pixel, float end)
        {
            float x = pixel.x + 0.5f - 0.125f;
            float y = pixel.y + 0.5f + 1.25f;
            float2 e = new float2(1f, 0f);

            while (y < end && e.x > 0.8281f && e.y == 0f)
            {
                float4 tap = SampleEdge(new float2(x, y));
                e = new float2(tap.x, tap.y);
                y = y + 2f;
            }

            float offset = 3.25f - (255f / 127f) * SearchLength(new float2(e.y, e.x), 0.5f);
            return y - offset;
        }

        /// <summary>Coverage areas for a horizontal/vertical pattern.</summary>
        private float2 Area(float2 distance, float e1, float e2, float offset)
        {
            float2 coord = new float2(
                AREATEX_MAX_DISTANCE * math.round(4f * e1) + distance.x,
                AREATEX_MAX_DISTANCE * math.round(4f * e2) + distance.y);

            float4 tap = SampleArea(new float2(
                coord.x + 0.5f,
                coord.y + 0.5f + AREATEX_HEIGHT * AREATEX_SUBTEX_SIZE * offset));
            return new float2(tap.x, tap.y);
        }

        /// <summary>Coverage areas for a diagonal pattern.</summary>
        private float2 AreaDiag(float2 distance, float2 e, float offset)
        {
            float2 coord = new float2(
                AREATEX_MAX_DISTANCE_DIAG * e.x + distance.x,
                AREATEX_MAX_DISTANCE_DIAG * e.y + distance.y);

            float4 tap = SampleArea(new float2(
                coord.x + 0.5f + AREATEX_WIDTH * 0.5f,
                coord.y + 0.5f + AREATEX_HEIGHT * AREATEX_SUBTEX_SIZE * offset));
            return new float2(tap.x, tap.y);
        }

        /// <summary>Distance search along a diagonal; returns (steps, last edge value).</summary>
        private float4 SearchDiag1(int2 pixel, int2 direction)
        {
            float steps = -1f;
            float found = 1f;
            int travelled = 0;
            float2 e = new float2(0f, 0f);

            while (steps < (float)(maxSearchStepsDiag - 1) && found > 0.9f)
            {
                steps = steps + 1f;
                travelled = travelled + 1;
                int2 position = new int2(
                    pixel.x + direction.x * travelled,
                    pixel.y + direction.y * travelled);
                float4 tap = LoadEdge(position);
                e = new float2(tap.x, tap.y);
                found = (e.x + e.y) * 0.5f;
            }

            return new float4(steps, found, 0f, 0f);
        }

        /// <summary>Diagonal search that reads two crossing edges per bilinear gather.</summary>
        private float4 SearchDiag2(int2 pixel, int2 direction)
        {
            float steps = -1f;
            float found = 1f;
            int travelled = 0;
            float2 e = new float2(0f, 0f);

            while (steps < (float)(maxSearchStepsDiag - 1) && found > 0.9f)
            {
                steps = steps + 1f;
                travelled = travelled + 1;
                float2 position = new float2(
                    pixel.x + 0.5f + 0.25f + direction.x * travelled,
                    pixel.y + 0.5f + direction.y * travelled);
                float4 tap = SampleEdge(position);
                e = DecodeDiagBilinearAccess(new float2(tap.x, tap.y));
                found = (e.x + e.y) * 0.5f;
            }

            return new float4(steps, found, 0f, 0f);
        }

        /// <summary>Searches both diagonal directions and returns their blend weights.</summary>
        private float2 CalculateDiagWeights(int2 pixel, float2 e)
        {
            float2 weights = new float2(0f, 0f);
            float4 d = new float4(0f, 0f, 0f, 0f);

            if (e.x > 0f)
            {
                float4 left = SearchDiag1(pixel, new int2(-1, 1));
                d.x = left.x;
                d.z = left.y;
                if (left.y > 0.9f) d.x = d.x + 1f;
            }

            float4 right = SearchDiag1(pixel, new int2(1, -1));
            d.y = right.x;
            d.w = right.y;

            if (d.x + d.y > 2f)
            {
                float4 coords = new float4(
                    pixel.x + 0.5f + (-d.x + 0.25f),
                    pixel.y + 0.5f + d.x,
                    pixel.x + 0.5f + d.y,
                    pixel.y + 0.5f + (-d.y - 0.25f));

                float4 first = SampleEdge(new float2(coords.x - 1f, coords.y));
                float4 second = SampleEdge(new float2(coords.z + 1f, coords.w));
                float4 c = new float4(first.x, first.y, second.x, second.y);
                float4 decoded = DecodeDiagBilinearAccess4(c);
                float2 cc = new float2(
                    2f * decoded.y + decoded.x,
                    2f * decoded.w + decoded.z);

                if (d.z < 0.9f) cc.x = 0f;
                if (d.w < 0.9f) cc.y = 0f;

                float2 area = AreaDiag(new float2(d.x, d.y), cc, 0f);
                weights = new float2(weights.x + area.x, weights.y + area.y);
            }

            d.x = 0f;
            d.z = 0f;
            float4 up = SearchDiag2(pixel, new int2(-1, -1));
            d.x = up.x;
            d.z = up.y;

            if (LoadEdge(new int2(pixel.x + 1, pixel.y)).x > 0f)
            {
                float4 down = SearchDiag2(pixel, new int2(1, 1));
                d.y = down.x;
                d.w = down.y;
                if (down.y > 0.9f) d.y = d.y + 1f;
            }
            else
            {
                d.y = 0f;
                d.w = 0f;
            }

            if (d.x + d.y > 2f)
            {
                float4 coords = new float4(
                    pixel.x + 0.5f - d.x,
                    pixel.y + 0.5f - d.x,
                    pixel.x + 0.5f + d.y,
                    pixel.y + 0.5f + d.y);

                float4 a = SampleEdge(new float2(coords.x - 1f, coords.y));
                float4 b = SampleEdge(new float2(coords.x, coords.y - 1f));
                float4 c = SampleEdge(new float2(coords.z + 1f, coords.w));
                float cx = a.y;
                float cy = b.x;
                float cz = c.y;
                float cw = c.x;

                float2 cc = new float2(2f * cx + cy, 2f * cz + cw);
                if (d.z < 0.9f) cc.x = 0f;
                if (d.w < 0.9f) cc.y = 0f;

                float2 area = AreaDiag(new float2(d.x, d.y), cc, 0f);
                weights = new float2(weights.x + area.y, weights.y + area.x);
            }

            return weights;
        }

        /// <summary>Rounds corner patterns down so sharp geometric features survive.</summary>
        private float2 ApplyHorizontalCorner(float2 weights, float4 coords, float2 d)
        {
            if (cornerRounding <= 0) return weights;

            float factor = 1f - (float)cornerRounding / 100f;
            float2 leftRight = new float2(
                d.x <= d.y ? 1f : 0f,
                d.y <= d.x ? 1f : 0f);
            float sum = leftRight.x + leftRight.y;
            float2 rounding = new float2(
                sum > 0f ? factor * leftRight.x / sum : 0f,
                sum > 0f ? factor * leftRight.y / sum : 0f);

            float2 scale = new float2(1f, 1f);
            float4 s1 = SampleEdge(new float2(coords.x, coords.y + 1f));
            scale.x = scale.x - rounding.x * s1.x;
            float4 s2 = SampleEdge(new float2(coords.z + 1f, coords.w + 1f));
            scale.x = scale.x - rounding.y * s2.x;
            float4 s3 = SampleEdge(new float2(coords.x, coords.y - 2f));
            scale.y = scale.y - rounding.x * s3.x;
            float4 s4 = SampleEdge(new float2(coords.z + 1f, coords.w - 2f));
            scale.y = scale.y - rounding.y * s4.x;

            scale = math.saturate(scale);
            return new float2(weights.x * scale.x, weights.y * scale.y);
        }

        /// <summary>Rounds corner patterns down so sharp geometric features survive.</summary>
        private float2 ApplyVerticalCorner(float2 weights, float4 coords, float2 d)
        {
            if (cornerRounding <= 0) return weights;

            float factor = 1f - (float)cornerRounding / 100f;
            float2 leftRight = new float2(
                d.x <= d.y ? 1f : 0f,
                d.y <= d.x ? 1f : 0f);
            float sum = leftRight.x + leftRight.y;
            float2 rounding = new float2(
                sum > 0f ? factor * leftRight.x / sum : 0f,
                sum > 0f ? factor * leftRight.y / sum : 0f);

            float2 scale = new float2(1f, 1f);
            float4 s1 = SampleEdge(new float2(coords.x + 1f, coords.y));
            scale.x = scale.x - rounding.x * s1.y;
            float4 s2 = SampleEdge(new float2(coords.z + 1f, coords.w + 1f));
            scale.x = scale.x - rounding.y * s2.y;
            float4 s3 = SampleEdge(new float2(coords.x - 2f, coords.y));
            scale.y = scale.y - rounding.x * s3.y;
            float4 s4 = SampleEdge(new float2(coords.z - 2f, coords.w + 1f));
            scale.y = scale.y - rounding.y * s4.y;

            scale = math.saturate(scale);
            return new float2(weights.x * scale.x, weights.y * scale.y);
        }

        /// <summary>Blend weights for a horizontal (north) edge.</summary>
        private float2 CalculateHorizontalWeights(int2 pixel)
        {
            float steps = (float)maxSearchSteps;
            float endLeft = pixel.x + 0.5f - 0.25f - 2f * steps;
            float endRight = pixel.x + 0.5f + 1.25f + 2f * steps;

            float left = SearchXLeft(pixel, endLeft);
            float crossingY = pixel.y + 0.5f - 0.25f;
            float4 leftSample = SampleEdge(new float2(left, crossingY));
            float e1 = leftSample.x;

            float right = SearchXRight(pixel, endRight);
            float distanceLeft = math.abs(math.round(left - (pixel.x + 0.5f)));
            float distanceRight = math.abs(math.round(right - (pixel.x + 0.5f)));

            float4 rightSample = SampleEdge(new float2(right + 1f, crossingY));
            float e2 = rightSample.x;

            float2 sqrtDistance = new float2(math.sqrt(distanceLeft), math.sqrt(distanceRight));
            float2 weights = Area(sqrtDistance, e1, e2, 0f);

            return ApplyHorizontalCorner(
                weights,
                new float4(left, pixel.y + 0.5f, right, pixel.y + 0.5f),
                new float2(distanceLeft, distanceRight));
        }

        /// <summary>Blend weights for a vertical (west) edge.</summary>
        private float2 CalculateVerticalWeights(int2 pixel)
        {
            float steps = (float)maxSearchSteps;
            float endUp = pixel.y + 0.5f - 0.25f - 2f * steps;
            float endDown = pixel.y + 0.5f + 1.25f + 2f * steps;

            float up = SearchYUp(pixel, endUp);
            float crossingX = pixel.x + 0.5f - 0.25f;
            float4 upSample = SampleEdge(new float2(crossingX, up));
            float e1 = upSample.y;

            float down = SearchYDown(pixel, endDown);
            float distanceUp = math.abs(math.round(up - (pixel.y + 0.5f)));
            float distanceDown = math.abs(math.round(down - (pixel.y + 0.5f)));

            float4 downSample = SampleEdge(new float2(crossingX, down + 1f));
            float e2 = downSample.y;

            float2 sqrtDistance = new float2(math.sqrt(distanceUp), math.sqrt(distanceDown));
            float2 weights = Area(sqrtDistance, e1, e2, 0f);

            return ApplyVerticalCorner(
                weights,
                new float4(pixel.x + 0.5f, up, pixel.x + 0.5f, down),
                new float2(distanceUp, distanceDown));
        }

        /// <summary>Calculates one pixel of blend weights.</summary>
        [Kernel(8, 8, 1)]
        public void Execute(uint3 id)
        {
            int2 pixel = new int2((int)id.x, (int)id.y);
            if (pixel.x >= width || pixel.y >= height) return;

            float4 edgeSample = LoadEdge(pixel);
            float2 e = new float2(edgeSample.x, edgeSample.y);
            float4 weights = new float4(0f, 0f, 0f, 0f);

            if (e.y > 0f)
            {
                float2 diagonal = new float2(0f, 0f);
                if (diagonalDetection != 0)
                    diagonal = CalculateDiagWeights(pixel, e);

                // A diagonal hit takes priority and skips the orthogonal search.
                if (diagonal.x == -diagonal.y)
                {
                    float2 horizontal = CalculateHorizontalWeights(pixel);
                    weights.x = horizontal.x;
                    weights.y = horizontal.y;
                }
                else
                {
                    weights.x = diagonal.x;
                    weights.y = diagonal.y;
                    e.x = 0f;
                }
            }

            if (e.x > 0f)
            {
                float2 vertical = CalculateVerticalWeights(pixel);
                weights.z = vertical.x;
                weights.w = vertical.y;
            }

            blendTexture[pixel] = weights;
        }
    }
}
