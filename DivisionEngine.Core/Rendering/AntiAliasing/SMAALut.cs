//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
// Ported from the MIT-licensed SMAA reference generators, Copyright (c) 2013
// Jorge Jimenez et al. See THIRD_PARTY_NOTICES.md.
//
using DivisionEngine.MathLib;

namespace DivisionEngine.Rendering.AntiAliasing
{
    /// <summary>
    /// CPU-generated lookup tables for SMAA: the 160x560 area texture and the 64x16
    /// search texture.
    /// </summary>
    /// <remarks>
    /// <para>
    /// SMAA precomputes the pixel coverage of every pattern it can classify. The area
    /// texture answers "for this edge pattern and these distances to both ends of the
    /// line, how much of the pixel does the geometry cover?", and the search texture
    /// resolves the last search step to a sub-pixel distance. Both are normally shipped
    /// as DDS/header blobs; generating them keeps the repository free of opaque data and
    /// guarantees the tables always match the constants in <see cref="SMAAWeightShader"/>.
    /// </para>
    /// <para>
    /// This is a direct port of the MIT-licensed reference generators
    /// (<c>Scripts/AreaTex.py</c> and <c>Scripts/SearchTex.py</c> from
    /// http://www.iryoku.com/smaa/) by Jorge Jimenez et al. The arithmetic is kept in
    /// <see cref="double"/> so the result is byte-identical to those scripts: the tables
    /// are quantised to 8 bits, and single-precision rounding can otherwise flip a texel
    /// at a boundary.
    /// </para>
    /// </remarks>
    internal static class SMAALut
    {
        /// <summary>Area texture width in texels.</summary>
        public const int AreaWidth = 160;

        /// <summary>Area texture height in texels.</summary>
        public const int AreaHeight = 560;

        /// <summary>Search texture width in texels (cropped, power of two).</summary>
        public const int SearchWidth = 64;

        /// <summary>Search texture height in texels (cropped, power of two).</summary>
        public const int SearchHeight = 16;

        /// <summary>Side of one orthogonal pattern sub-texture.</summary>
        private const int OrthoSize = 16;

        /// <summary>Side of one diagonal pattern sub-texture.</summary>
        private const int DiagSize = 20;

        /// <summary>Sub-pixel samples per axis used to measure diagonal coverage.</summary>
        private const int DiagSamples = 30;

        /// <summary>Distance over which small U-patterns are smoothed.</summary>
        private const double SmoothMaxDistance = 32.0;

        /// <summary>Per-pattern placement inside the orthogonal half of the area texture.</summary>
        private static readonly (int X, int Y)[] EdgesOrtho =
        [
            (0, 0), (3, 0), (0, 3), (3, 3), (1, 0), (4, 0), (1, 3), (4, 3),
            (0, 1), (3, 1), (0, 4), (3, 4), (1, 1), (4, 1), (1, 4), (4, 4),
        ];

        /// <summary>Per-pattern placement inside the diagonal half of the area texture.</summary>
        private static readonly (int X, int Y)[] EdgesDiag =
        [
            (0, 0), (1, 0), (0, 2), (1, 2), (2, 0), (3, 0), (2, 2), (3, 2),
            (0, 1), (1, 1), (0, 3), (1, 3), (2, 1), (3, 1), (2, 3), (3, 3),
        ];

        /// <summary>Sub-pixel sample offsets for the orthogonal area rows.</summary>
        private static readonly double[] OrthoOffsets = [0.0, -0.25, 0.25, -0.125, 0.125, -0.375, 0.375];

        /// <summary>Sub-pixel sample offsets for the diagonal area rows.</summary>
        private static readonly (double X, double Y)[] DiagOffsets =
        [
            (0.0, 0.0), (0.25, -0.25), (-0.25, 0.25), (0.125, -0.125), (-0.125, 0.125),
        ];

        private static readonly Lazy<Data> Cached = new(GenerateData, isThreadSafe: true);

        /// <summary>Generated lookup tables, built once per process.</summary>
        public sealed class Data
        {
            /// <summary>Area texture: R/G hold the two coverage areas.</summary>
            public required float4[] Area { get; init; }

            /// <summary>Search texture: R holds the last-step distance.</summary>
            public required float4[] Search { get; init; }
        }

        /// <summary>Gets the generated lookup tables, generating them on first use.</summary>
        public static Data Instance => Cached.Value;

        /// <summary>
        /// Generates the raw 8-bit area texture in R8G8 layout (row-major, two bytes per
        /// texel). Exposed for the CLI's table dump and for regression comparisons.
        /// </summary>
        public static byte[] GenerateAreaRgBytes()
        {
            byte[] bytes = new byte[AreaWidth * AreaHeight * 2];

            for (int offsetIndex = 0; offsetIndex < OrthoOffsets.Length; offsetIndex++)
            {
                int row = offsetIndex;
                double offset = OrthoOffsets[offsetIndex];
                Parallel.For(0, 16, pattern =>
                {
                    (int edgeX, int edgeY) = EdgesOrtho[pattern];
                    for (int right = 0; right < OrthoSize; right++)
                    {
                        int y = right + OrthoSize * edgeY + 5 * OrthoSize * row;
                        for (int left = 0; left < OrthoSize; left++)
                        {
                            (double a, double b) = AreaOrtho(pattern, left * left, right * right, offset);
                            int x = left + OrthoSize * edgeX;
                            int index = (y * AreaWidth + x) * 2;
                            bytes[index] = ToByte(a);
                            bytes[index + 1] = ToByte(b);
                        }
                    }
                });
            }

            for (int offsetIndex = 0; offsetIndex < DiagOffsets.Length; offsetIndex++)
            {
                int row = offsetIndex;
                (double offsetX, double offsetY) = DiagOffsets[offsetIndex];
                Parallel.For(0, 16, pattern =>
                {
                    (int edgeX, int edgeY) = EdgesDiag[pattern];
                    for (int right = 0; right < DiagSize; right++)
                    {
                        int y = right + DiagSize * edgeY + 4 * DiagSize * row;
                        for (int left = 0; left < DiagSize; left++)
                        {
                            (double a, double b) = AreaDiag(pattern, left, right, offsetX, offsetY);
                            int x = 5 * OrthoSize + left + DiagSize * edgeX;
                            int index = (y * AreaWidth + x) * 2;
                            bytes[index] = ToByte(a);
                            bytes[index + 1] = ToByte(b);
                        }
                    }
                });
            }

            return bytes;
        }

        /// <summary>
        /// Generates the raw 8-bit search texture (row-major, one byte per texel).
        /// Exposed for the CLI's table dump and for regression comparisons.
        /// </summary>
        public static byte[] GenerateSearchBytes()
        {
            // The generator builds a 66x33 image, then crops it to the power-of-two
            // 64x16 region and flips it for the shader's coordinate mapping.
            int[,] image = new int[33, 66];

            Dictionary<double, (int A, int B, int C, int D)> edge = [];
            for (int a = 0; a < 2; a++)
            {
                for (int b = 0; b < 2; b++)
                {
                    for (int c = 0; c < 2; c++)
                    {
                        for (int d = 0; d < 2; d++)
                        {
                            edge[Bilinear(a, b, c, d)] = (a, b, c, d);
                        }
                    }
                }
            }

            for (int x = 0; x < 33; x++)
            {
                for (int y = 0; y < 33; y++)
                {
                    double tx = 0.03125 * x;
                    double ty = 0.03125 * y;
                    if (!edge.TryGetValue(tx, out (int A, int B, int C, int D) left) ||
                        !edge.TryGetValue(ty, out (int A, int B, int C, int D) top))
                    {
                        continue;
                    }

                    image[y, x] = 127 * DeltaLeft(left, top);
                    image[y, 33 + x] = 127 * DeltaRight(left, top);
                }
            }

            byte[] bytes = new byte[SearchWidth * SearchHeight];
            for (int y = 0; y < SearchHeight; y++)
            {
                // Crop rows 17..32, then flip top to bottom.
                int sourceRow = 32 - y;
                for (int x = 0; x < SearchWidth; x++)
                    bytes[y * SearchWidth + x] = (byte)image[sourceRow, x];
            }

            return bytes;
        }

        private static Data GenerateData()
        {
            byte[] areaBytes = GenerateAreaRgBytes();
            byte[] searchBytes = GenerateSearchBytes();

            float4[] area = new float4[AreaWidth * AreaHeight];
            for (int i = 0; i < area.Length; i++)
            {
                area[i] = new float4(
                    areaBytes[i * 2] / 255f,
                    areaBytes[i * 2 + 1] / 255f,
                    0f,
                    0f);
            }

            float4[] search = new float4[SearchWidth * SearchHeight];
            for (int i = 0; i < search.Length; i++)
            {
                float value = searchBytes[i] / 255f;
                search[i] = new float4(value, value, value, 1f);
            }

            return new Data { Area = area, Search = search };
        }

        /// <summary>
        /// Calculates the area for one orthogonal pattern and distances to the left and
        /// right of the line, biased by a sub-pixel offset.
        /// </summary>
        private static (double A, double B) AreaOrtho(int pattern, int left, int right, double offset)
        {
            double d = left + right + 1;
            double o1 = 0.5 + offset;
            double o2 = 0.5 + offset - 1.0;

            switch (pattern)
            {
                case 0:
                    return (0.0, 0.0);

                case 1:
                    if (left <= right)
                        return Area((0.0, o2), (d / 2.0, 0.0), left);
                    return (0.0, 0.0);

                case 2:
                    if (left >= right)
                        return Area((d / 2.0, 0.0), (d, o2), left);
                    return (0.0, 0.0);

                case 3:
                {
                    (double a1x, double a1y) = Area((0.0, o2), (d / 2.0, 0.0), left);
                    (double a2x, double a2y) = Area((d / 2.0, 0.0), (d, o2), left);
                    (double b1x, double b1y) = SmoothArea(d, a1x, a1y);
                    (double b2x, double b2y) = SmoothArea(d, a2x, a2y);
                    return (b1x + b2x, b1y + b2y);
                }

                case 4:
                    if (left <= right)
                        return Area((0.0, o1), (d / 2.0, 0.0), left);
                    return (0.0, 0.0);

                case 5:
                    return (0.0, 0.0);

                case 6:
                {
                    if (Math.Abs(offset) > 0.0)
                    {
                        (double a1x, double a1y) = Area((0.0, o1), (d, o2), left);
                        (double a2x, double a2y) = Area((0.0, o1), (d / 2.0, 0.0), left);
                        (double a3x, double a3y) = Area((d / 2.0, 0.0), (d, o2), left);
                        return ((a1x + a2x + a3x) / 2.0, (a1y + a2y + a3y) / 2.0);
                    }

                    return Area((0.0, o1), (d, o2), left);
                }

                case 7:
                    return Area((0.0, o1), (d, o2), left);

                case 8:
                    if (left >= right)
                        return Area((d / 2.0, 0.0), (d, o1), left);
                    return (0.0, 0.0);

                case 9:
                {
                    if (Math.Abs(offset) > 0.0)
                    {
                        (double a1x, double a1y) = Area((0.0, o2), (d, o1), left);
                        (double a2x, double a2y) = Area((0.0, o2), (d / 2.0, 0.0), left);
                        (double a3x, double a3y) = Area((d / 2.0, 0.0), (d, o1), left);
                        return ((a1x + a2x + a3x) / 2.0, (a1y + a2y + a3y) / 2.0);
                    }

                    return Area((0.0, o2), (d, o1), left);
                }

                case 10:
                    return (0.0, 0.0);

                case 11:
                    return Area((0.0, o2), (d, o1), left);

                case 12:
                {
                    (double a1x, double a1y) = Area((0.0, o1), (d / 2.0, 0.0), left);
                    (double a2x, double a2y) = Area((d / 2.0, 0.0), (d, o1), left);
                    (double b1x, double b1y) = SmoothArea(d, a1x, a1y);
                    (double b2x, double b2y) = SmoothArea(d, a2x, a2y);
                    return (b1x + b2x, b1y + b2y);
                }

                case 13:
                    return Area((0.0, o2), (d, o1), left);

                case 14:
                    return Area((0.0, o1), (d, o2), left);

                case 15:
                    return (0.0, 0.0);

                default:
                    return (0.0, 0.0);
            }
        }

        /// <summary>Calculates the area under a line for one pixel column.</summary>
        private static (double A, double B) Area((double X, double Y) p1, (double X, double Y) p2, double x)
        {
            double dx = p2.X - p1.X;
            double dy = p2.Y - p1.Y;
            double x1 = x;
            double x2 = x + 1.0;
            double y1 = p1.Y + dy * (x1 - p1.X) / dx;
            double y2 = p1.Y + dy * (x2 - p1.X) / dx;

            bool inside = (x1 >= p1.X && x1 < p2.X) || (x2 > p1.X && x2 <= p2.X);
            if (!inside) return (0.0, 0.0);

            bool trapezoid = Math.CopySign(1.0, y1) == Math.CopySign(1.0, y2) ||
                             Math.Abs(y1) < 1e-4 || Math.Abs(y2) < 1e-4;
            if (trapezoid)
            {
                double area = (y1 + y2) / 2.0;
                return area < 0.0 ? (Math.Abs(area), 0.0) : (0.0, Math.Abs(area));
            }

            double cross = -p1.Y * dx / dy + p1.X;
            double fraction = cross - Math.Truncate(cross);
            double a1 = cross > p1.X ? y1 * fraction / 2.0 : 0.0;
            double a2 = cross < p2.X ? y2 * (1.0 - fraction) / 2.0 : 0.0;
            double value = Math.Abs(a1) > Math.Abs(a2) ? a1 : -a2;
            return value < 0.0
                ? (Math.Abs(a1), Math.Abs(a2))
                : (Math.Abs(a2), Math.Abs(a1));
        }

        /// <summary>
        /// Blends the two halves of a symmetric pattern against each other for short
        /// distances, which keeps small U-shapes from splitting into two L-shapes.
        /// </summary>
        private static (double A, double B) SmoothArea(double d, double a1, double a2)
        {
            double b1 = Math.Sqrt(a1 * 2.0) * 0.5;
            double b2 = Math.Sqrt(a2 * 2.0) * 0.5;
            double p = Saturate(d / SmoothMaxDistance);
            return (Lerp(b1, a1, p), Lerp(b2, a2, p));
        }

        /// <summary>
        /// Calculates the area for one diagonal pattern and distances to both ends of the
        /// diagonal line, biased by a sub-pixel offset.
        /// </summary>
        private static (double A, double B) AreaDiag(int pattern, int left, int right, double offsetX, double offsetY)
        {
            double d = left + right + 1;

            switch (pattern)
            {
                case 0:
                {
                    (double a1x, double a1y) = DiagArea((1.0, 1.0), (1.0 + d, 1.0 + d), left, offsetX, offsetY, pattern);
                    (double a2x, double a2y) = DiagArea((1.0, 0.0), (1.0 + d, d), left, offsetX, offsetY, pattern);
                    return ((a1x + a2x) / 2.0, (a1y + a2y) / 2.0);
                }

                case 1:
                {
                    (double a1x, double a1y) = DiagArea((1.0, 0.0), (0.0 + d, 0.0 + d), left, offsetX, offsetY, pattern);
                    (double a2x, double a2y) = DiagArea((1.0, 0.0), (1.0 + d, d), left, offsetX, offsetY, pattern);
                    return ((a1x + a2x) / 2.0, (a1y + a2y) / 2.0);
                }

                case 2:
                {
                    (double a1x, double a1y) = DiagArea((0.0, 0.0), (1.0 + d, d), left, offsetX, offsetY, pattern);
                    (double a2x, double a2y) = DiagArea((1.0, 0.0), (1.0 + d, d), left, offsetX, offsetY, pattern);
                    return ((a1x + a2x) / 2.0, (a1y + a2y) / 2.0);
                }

                case 3:
                    return DiagArea((1.0, 0.0), (1.0 + d, d), left, offsetX, offsetY, pattern);

                case 4:
                {
                    (double a1x, double a1y) = DiagArea((1.0, 1.0), (0.0 + d, 0.0 + d), left, offsetX, offsetY, pattern);
                    (double a2x, double a2y) = DiagArea((1.0, 1.0), (1.0 + d, d), left, offsetX, offsetY, pattern);
                    return ((a1x + a2x) / 2.0, (a1y + a2y) / 2.0);
                }

                case 5:
                {
                    (double a1x, double a1y) = DiagArea((1.0, 1.0), (0.0 + d, 0.0 + d), left, offsetX, offsetY, pattern);
                    (double a2x, double a2y) = DiagArea((1.0, 0.0), (1.0 + d, d), left, offsetX, offsetY, pattern);
                    return ((a1x + a2x) / 2.0, (a1y + a2y) / 2.0);
                }

                case 6:
                    return DiagArea((1.0, 1.0), (1.0 + d, d), left, offsetX, offsetY, pattern);

                case 7:
                {
                    (double a1x, double a1y) = DiagArea((1.0, 1.0), (1.0 + d, d), left, offsetX, offsetY, pattern);
                    (double a2x, double a2y) = DiagArea((1.0, 0.0), (1.0 + d, d), left, offsetX, offsetY, pattern);
                    return ((a1x + a2x) / 2.0, (a1y + a2y) / 2.0);
                }

                case 8:
                {
                    (double a1x, double a1y) = DiagArea((0.0, 0.0), (1.0 + d, 1.0 + d), left, offsetX, offsetY, pattern);
                    (double a2x, double a2y) = DiagArea((1.0, 0.0), (1.0 + d, 1.0 + d), left, offsetX, offsetY, pattern);
                    return ((a1x + a2x) / 2.0, (a1y + a2y) / 2.0);
                }

                case 9:
                    return DiagArea((1.0, 0.0), (1.0 + d, 1.0 + d), left, offsetX, offsetY, pattern);

                case 10:
                {
                    (double a1x, double a1y) = DiagArea((0.0, 0.0), (1.0 + d, 1.0 + d), left, offsetX, offsetY, pattern);
                    (double a2x, double a2y) = DiagArea((1.0, 0.0), (1.0 + d, d), left, offsetX, offsetY, pattern);
                    return ((a1x + a2x) / 2.0, (a1y + a2y) / 2.0);
                }

                case 11:
                {
                    (double a1x, double a1y) = DiagArea((1.0, 0.0), (1.0 + d, 1.0 + d), left, offsetX, offsetY, pattern);
                    (double a2x, double a2y) = DiagArea((1.0, 0.0), (1.0 + d, d), left, offsetX, offsetY, pattern);
                    return ((a1x + a2x) / 2.0, (a1y + a2y) / 2.0);
                }

                case 12:
                    return DiagArea((1.0, 1.0), (1.0 + d, 1.0 + d), left, offsetX, offsetY, pattern);

                case 13:
                {
                    (double a1x, double a1y) = DiagArea((1.0, 1.0), (1.0 + d, 1.0 + d), left, offsetX, offsetY, pattern);
                    (double a2x, double a2y) = DiagArea((1.0, 0.0), (1.0 + d, 1.0 + d), left, offsetX, offsetY, pattern);
                    return ((a1x + a2x) / 2.0, (a1y + a2y) / 2.0);
                }

                case 14:
                {
                    (double a1x, double a1y) = DiagArea((1.0, 1.0), (1.0 + d, 1.0 + d), left, offsetX, offsetY, pattern);
                    (double a2x, double a2y) = DiagArea((1.0, 1.0), (1.0 + d, d), left, offsetX, offsetY, pattern);
                    return ((a1x + a2x) / 2.0, (a1y + a2y) / 2.0);
                }

                case 15:
                {
                    (double a1x, double a1y) = DiagArea((1.0, 1.0), (1.0 + d, 1.0 + d), left, offsetX, offsetY, pattern);
                    (double a2x, double a2y) = DiagArea((1.0, 0.0), (1.0 + d, d), left, offsetX, offsetY, pattern);
                    return ((a1x + a2x) / 2.0, (a1y + a2y) / 2.0);
                }

                default:
                    return (0.0, 0.0);
            }
        }

        /// <summary>Measures both sides of one diagonal pattern by brute-force sampling.</summary>
        private static (double A, double B) DiagArea(
            (double X, double Y) p1,
            (double X, double Y) p2,
            int left,
            double offsetX,
            double offsetY,
            int pattern)
        {
            (int e1, int e2) = (EdgesDiag[pattern].X > 0 ? 1 : 0, EdgesDiag[pattern].Y > 0 ? 1 : 0);

            // The reference keys the offset off the edge-placement bit of the pattern:
            // e1/e2 here are exactly "does this pattern have a crossing edge on that side".
            (double X, double Y) q1 = e1 > 0 ? (p1.X + offsetX, p1.Y + offsetY) : p1;
            (double X, double Y) q2 = e2 > 0 ? (p2.X + offsetX, p2.Y + offsetY) : p2;

            double a1 = DiagArea1(q1, q2, 1.0 + left, 0.0 + left);
            double a2 = DiagArea1(q1, q2, 1.0 + left, 1.0 + left);
            return (1.0 - a1, a2);
        }

        /// <summary>
        /// Fraction of a pixel covered by the half-plane to one side of the line p1-p2,
        /// measured with a fixed 30x30 sub-pixel grid.
        /// </summary>
        private static double DiagArea1((double X, double Y) p1, (double X, double Y) p2, double px, double py)
        {
            bool degenerate = p1.X == p2.X && p1.Y == p2.Y;
            double xm = (p1.X + p2.X) / 2.0;
            double ym = (p1.Y + p2.Y) / 2.0;
            double a = p2.Y - p1.Y;
            double b = p1.X - p2.X;

            int covered = 0;
            for (int y = 0; y < DiagSamples; y++)
            {
                for (int x = 0; x < DiagSamples; x++)
                {
                    double ox = x / (double)(DiagSamples - 1);
                    double oy = y / (double)(DiagSamples - 1);
                    double sx = px + ox;
                    double sy = py + oy;
                    if (degenerate || a * (sx - xm) + b * (sy - ym) > 0.0)
                        covered++;
                }
            }

            return covered / (double)(DiagSamples * DiagSamples);
        }

        /// <summary>Bilinear fetch of four binary edges, matching the search table's encoding.</summary>
        private static double Bilinear(int e0, int e1, int e2, int e3)
        {
            double a = Lerp(e0, e1, 1.0 - 0.25);
            double b = Lerp(e2, e3, 1.0 - 0.25);
            return Lerp(a, b, 1.0 - 0.125);
        }

        /// <summary>Last-step distance to add when searching left.</summary>
        private static int DeltaLeft((int A, int B, int C, int D) left, (int A, int B, int C, int D) top)
        {
            int d = 0;
            if (top.D == 1) d += 1;
            if (d == 1 && top.C == 1 && left.B != 1 && left.D != 1) d += 1;
            return d;
        }

        /// <summary>Last-step distance to add when searching right.</summary>
        private static int DeltaRight((int A, int B, int C, int D) left, (int A, int B, int C, int D) top)
        {
            int d = 0;
            if (top.D == 1 && left.B != 1 && left.D != 1) d += 1;
            if (d == 1 && top.C == 1 && left.A != 1 && left.C != 1) d += 1;
            return d;
        }

        private static double Lerp(double a, double b, double p) => a + (b - a) * p;

        private static double Saturate(double value) => Math.Min(Math.Max(value, 0.0), 1.0);

        private static byte ToByte(double value) => (byte)Math.Clamp((int)(255.0 * value), 0, 255);
    }
}
