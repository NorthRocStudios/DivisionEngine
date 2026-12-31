//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
namespace DivisionEngine.MathUtilities
{
    /// <summary>
    /// A collection of predefined colors and dependency-light color helpers.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every color is a normalized DivisionMath <c>float4</c>: <c>x</c>, <c>y</c> and <c>z</c>
    /// hold the red, green and blue channels in the range [0, 1], and <c>w</c> holds alpha
    /// (1 = opaque, 0 = transparent). The existing color fields and their values are stable
    /// public API: the editor, scene components and the Developer window's reflected color list
    /// (which enumerates the public static <c>float4</c> fields) all read them.
    /// </para>
    /// <para>
    /// The helpers in this class operate directly on the four channels so they stay cheap and
    /// usable from UI code, tools and gameplay code as well as shader-adjacent code. They do
    /// no color-space conversion beyond the explicit sRGB-style byte/hex and HSV mappings;
    /// values are blended and compared as stored.
    /// </para>
    /// </remarks>
    public static class ColorPalette
    {
        // ------------------------------------------------------------------------------------
        // Palette colors
        // ------------------------------------------------------------------------------------
        // Fields are grouped for discoverability only; names and component values are unchanged.
        // Keep every existing field because tools, components and saved scenes reference them.

        #region Neutrals and grays
        public static readonly float4 White = new(1f, 1f, 1f, 1f);
        public static readonly float4 Black = new(0f, 0f, 0f, 1f);
        public static readonly float4 Transparent = new(0f, 0f, 0f, 0f);
        public static readonly float4 Gray = new(0.5f, 0.5f, 0.5f, 1f);
        public static readonly float4 Silver = new(0.75f, 0.75f, 0.75f, 1f);
        public static readonly float4 SlateGray = new(0.44f, 0.5f, 0.56f, 1f);
        #endregion

        #region Primary and secondary
        public static readonly float4 Red = new(1f, 0f, 0f, 1f);
        public static readonly float4 Green = new(0f, 1f, 0f, 1f);
        public static readonly float4 Blue = new(0f, 0f, 1f, 1f);
        public static readonly float4 Yellow = new(1f, 1f, 0f, 1f);
        public static readonly float4 Cyan = new(0f, 1f, 1f, 1f);
        public static readonly float4 Magenta = new(1f, 0f, 1f, 1f);
        #endregion

        #region Reds, pinks and warm tones
        public static readonly float4 Orange = new(1f, 0.65f, 0f, 1f);
        public static readonly float4 Brown = new(0.6f, 0.4f, 0.2f, 1f);
        public static readonly float4 Pink = new(1f, 0.75f, 0.8f, 1f);
        public static readonly float4 Coral = new(1f, 0.5f, 0.31f, 1f);
        public static readonly float4 Maroon = new(0.5f, 0f, 0f, 1f);
        public static readonly float4 Gold = new(1f, 0.84f, 0f, 1f);
        public static readonly float4 Salmon = new(0.98f, 0.5f, 0.45f, 1f);
        public static readonly float4 Chocolate = new(0.82f, 0.41f, 0.12f, 1f);
        public static readonly float4 Crimson = new(0.86f, 0.08f, 0.24f, 1f);
        public static readonly float4 Khaki = new(0.94f, 0.9f, 0.55f, 1f);
        public static readonly float4 Peach = new(1f, 0.85f, 0.73f, 1f);
        public static readonly float4 Wheat = new(0.96f, 0.87f, 0.7f, 1f);
        public static readonly float4 SalmonPink = new(1f, 0.57f, 0.64f, 1f);
        public static readonly float4 Tomato = new(1f, 0.39f, 0.28f, 1f);
        public static readonly float4 HotPink = new(1f, 0.41f, 0.71f, 1f);
        public static readonly float4 LightCoral = new(0.94f, 0.5f, 0.5f, 1f);
        public static readonly float4 PaleVioletRed = new(0.86f, 0.44f, 0.58f, 1f);
        public static readonly float4 SandyBrown = new(0.96f, 0.64f, 0.38f, 1f);
        public static readonly float4 TomatoRed = new(1f, 0.39f, 0.28f, 1f);
        public static readonly float4 VioletRed = new(0.82f, 0.13f, 0.56f, 1f);
        public static readonly float4 YellowOrange = new(1f, 0.8f, 0.2f, 1f);
        public static readonly float4 Beige = new(0.96f, 0.96f, 0.86f, 1f);
        public static readonly float4 FireBrick = new(0.7f, 0.13f, 0.13f, 1f);
        public static readonly float4 Goldenrod = new(0.85f, 0.65f, 0.13f, 1f);
        public static readonly float4 RosyBrown = new(0.74f, 0.56f, 0.56f, 1f);
        #endregion

        #region Greens
        public static readonly float4 Lime = new(0.75f, 1f, 0f, 1f);
        public static readonly float4 Olive = new(0.5f, 0.5f, 0f, 1f);
        public static readonly float4 Mint = new(0.6f, 1f, 0.6f, 1f);
        public static readonly float4 SeaGreen = new(0.18f, 0.55f, 0.34f, 1f);
        public static readonly float4 YellowGreen = new(0.6f, 0.8f, 0.2f, 1f);
        public static readonly float4 ForestGreen = new(0.13f, 0.55f, 0.13f, 1f);
        public static readonly float4 MediumSeaGreen = new(0.24f, 0.7f, 0.44f, 1f);
        public static readonly float4 OliveDrab = new(0.42f, 0.56f, 0.14f, 1f);
        public static readonly float4 PaleGreen = new(0.6f, 0.98f, 0.6f, 1f);
        public static readonly float4 Chartreuse = new(0.5f, 1f, 0f, 1f);
        public static readonly float4 SpringGreen = new(0f, 1f, 0.5f, 1f);
        #endregion

        #region Blues, cyans and purples
        public static readonly float4 Purple = new(0.5f, 0f, 0.5f, 1f);
        public static readonly float4 Teal = new(0f, 0.5f, 0.5f, 1f);
        public static readonly float4 Navy = new(0f, 0f, 0.5f, 1f);
        public static readonly float4 Turquoise = new(0.25f, 0.88f, 0.82f, 1f);
        public static readonly float4 Violet = new(0.93f, 0.51f, 0.93f, 1f);
        public static readonly float4 Indigo = new(0.29f, 0f, 0.51f, 1f);
        public static readonly float4 Lavender = new(0.9f, 0.9f, 0.98f, 1f);
        public static readonly float4 SkyBlue = new(0.53f, 0.81f, 0.92f, 1f);
        public static readonly float4 TurquoiseBlue = new(0.25f, 0.88f, 0.82f, 1f);
        public static readonly float4 ElectricBlue = new(0.49f, 0.98f, 1f, 1f);
        public static readonly float4 DeepSkyBlue = new(0f, 0.75f, 1f, 1f);
        public static readonly float4 DarkOrchid = new(0.6f, 0.2f, 0.8f, 1f);
        public static readonly float4 MidnightBlue = new(0.1f, 0.1f, 0.44f, 1f);
        public static readonly float4 Azure = new(0f, 1f, 1f, 1f);
        public static readonly float4 DarkCyan = new(0f, 0.55f, 0.55f, 1f);
        public static readonly float4 LightSeaGreen = new(0.13f, 0.7f, 0.67f, 1f);
        public static readonly float4 MediumOrchid = new(0.73f, 0.33f, 0.83f, 1f);
        public static readonly float4 SlateBlue = new(0.42f, 0.35f, 0.8f, 1f);
        public static readonly float4 Plum = new(0.87f, 0.63f, 0.87f, 1f);
        #endregion

        // ------------------------------------------------------------------------------------
        // Color conversions
        // ------------------------------------------------------------------------------------

        /// <summary>
        /// Parses a CSS-style hexadecimal color string into a normalized RGBA color.
        /// </summary>
        /// <remarks>
        /// Accepts <c>#RGB</c>, <c>#RGBA</c>, <c>#RRGGBB</c> and <c>#RRGGBBAA</c> (the leading
        /// <c>#</c> is optional; surrounding whitespace is ignored). Short forms expand each digit,
        /// so <c>#F80</c> is <c>#FF8800</c>. Hex digits are interpreted as sRGB-encoded bytes.
        /// </remarks>
        /// <param name="hex">Hexadecimal color string to parse.</param>
        /// <returns>The parsed color with RGBA components in [0, 1].</returns>
        /// <exception cref="ArgumentNullException"><paramref name="hex"/> is <see langword="null"/>.</exception>
        /// <exception cref="FormatException"><paramref name="hex"/> is not a supported hexadecimal color.</exception>
        public static float4 FromHex(string hex)
        {
            if (hex is null) throw new ArgumentNullException(nameof(hex));
            if (!TryFromHex(hex, out float4 color))
                throw new FormatException($"'{hex}' is not a valid hex color. Expected #RGB, #RGBA, #RRGGBB or #RRGGBBAA.");
            return color;
        }

        /// <summary>
        /// Attempts to parse a hexadecimal color string. See <see cref="FromHex"/> for the accepted forms.
        /// </summary>
        /// <param name="hex">Hexadecimal color string to parse; may be <see langword="null"/>.</param>
        /// <param name="color">The parsed color when the method returns <see langword="true"/>; otherwise <c>default</c>.</param>
        /// <returns><see langword="true"/> when the string was parsed; otherwise <see langword="false"/>.</returns>
        public static bool TryFromHex(string? hex, out float4 color)
        {
            color = default;
            if (string.IsNullOrWhiteSpace(hex)) return false;

            ReadOnlySpan<char> digits = hex.AsSpan().Trim();
            if (digits.Length > 0 && digits[0] == '#') digits = digits[1..];
            if (digits.Length is not (3 or 4 or 6 or 8)) return false;

            Span<int> nibbles = stackalloc int[digits.Length];
            for (int i = 0; i < digits.Length; i++)
            {
                int nibble = HexDigit(digits[i]);
                if (nibble < 0) return false;
                nibbles[i] = nibble;
            }

            float r, g, b, a;
            if (digits.Length <= 4)
            {
                r = (nibbles[0] * 17) / 255f;
                g = (nibbles[1] * 17) / 255f;
                b = (nibbles[2] * 17) / 255f;
                a = digits.Length == 4 ? (nibbles[3] * 17) / 255f : 1f;
            }
            else
            {
                r = (nibbles[0] * 16 + nibbles[1]) / 255f;
                g = (nibbles[2] * 16 + nibbles[3]) / 255f;
                b = (nibbles[4] * 16 + nibbles[5]) / 255f;
                a = digits.Length == 8 ? (nibbles[6] * 16 + nibbles[7]) / 255f : 1f;
            }

            color = new float4(r, g, b, a);
            return true;
        }

        /// <summary>
        /// Formats a color as an uppercase hexadecimal string.
        /// </summary>
        /// <remarks>
        /// RGB channels are clamped to [0, 1] and rounded to the nearest byte before formatting.
        /// </remarks>
        /// <param name="color">Color to format.</param>
        /// <param name="includeAlpha">
        /// When <see langword="true"/>, appends the alpha channel as two hex digits (<c>#RRGGBBAA</c>);
        /// otherwise returns <c>#RRGGBB</c>.
        /// </param>
        /// <returns>The formatted color, for example <c>#FF8800</c> or <c>#FF880080</c>.</returns>
        public static string ToHex(float4 color, bool includeAlpha = false)
        {
            int r = ToByte(color.x);
            int g = ToByte(color.y);
            int b = ToByte(color.z);
            return includeAlpha
                ? $"#{r:X2}{g:X2}{b:X2}{ToByte(color.w):X2}"
                : $"#{r:X2}{g:X2}{b:X2}";
        }

        /// <summary>
        /// Creates a color from hue, saturation and value (HSV).
        /// </summary>
        /// <param name="hue">Hue in degrees; wraps around the color wheel (360&#176; == 0&#176;).</param>
        /// <param name="saturation">Saturation in [0, 1]; 0 produces a gray.</param>
        /// <param name="value">Value (brightness) in [0, 1]; 0 produces black.</param>
        /// <param name="alpha">Alpha in [0, 1]; defaults to 1 (opaque).</param>
        /// <returns>The equivalent RGBA color.</returns>
        public static float4 FromHSV(float hue, float saturation, float value, float alpha = 1f)
        {
            float s = Math.Clamp01(saturation);
            float v = Math.Clamp01(value);
            float h = hue % 360f;
            if (h < 0f) h += 360f;

            float sector = h / 60f;
            int index = (int)Math.Floor(sector) % 6;
            float f = sector - Math.Floor(sector);
            float p = v * (1f - s);
            float q = v * (1f - s * f);
            float t = v * (1f - s * (1f - f));

            (float r, float g, float b) = index switch
            {
                0 => (v, t, p),
                1 => (q, v, p),
                2 => (p, v, t),
                3 => (p, q, v),
                4 => (t, p, v),
                _ => (v, p, q),
            };
            return new float4(r, g, b, Math.Clamp01(alpha));
        }

        /// <summary>
        /// Converts a color to hue, saturation and value (HSV).
        /// </summary>
        /// <param name="color">Color to convert; alpha is ignored.</param>
        /// <returns>
        /// A <c>float3</c> holding hue in degrees [0, 360), saturation and value. RGB components
        /// are read as-is (not clamped), so the value component can exceed 1 for HDR colors.
        /// </returns>
        public static float3 ToHSV(float4 color)
        {
            float r = color.x;
            float g = color.y;
            float b = color.z;
            float max = Math.Max(r, Math.Max(g, b));
            float min = Math.Min(r, Math.Min(g, b));
            float delta = max - min;

            float hue = 0f;
            if (delta > 1e-6f)
            {
                if (max == r) hue = 60f * ((g - b) / delta);
                else if (max == g) hue = 60f * ((b - r) / delta + 2f);
                else hue = 60f * ((r - g) / delta + 4f);
                if (hue < 0f) hue += 360f;
            }

            float saturation = max > 1e-6f ? delta / max : 0f;
            return new float3(hue, saturation, max);
        }

        // ------------------------------------------------------------------------------------
        // Color manipulation
        // ------------------------------------------------------------------------------------

        /// <summary>
        /// Returns a copy of <paramref name="color"/> with its alpha replaced.
        /// </summary>
        /// <param name="color">Source color; RGB channels are preserved unchanged.</param>
        /// <param name="alpha">New alpha in [0, 1]; clamped.</param>
        /// <returns>The color with the requested opacity.</returns>
        public static float4 WithAlpha(float4 color, float alpha)
        {
            return new float4(color.x, color.y, color.z, Math.Clamp01(alpha));
        }

        /// <summary>
        /// Linearly interpolates two colors, including alpha.
        /// </summary>
        /// <param name="from">Color returned when <paramref name="t"/> is 0.</param>
        /// <param name="to">Color returned when <paramref name="t"/> is 1.</param>
        /// <param name="t">Blend factor; clamped to [0, 1].</param>
        /// <returns>The component-wise blend of <paramref name="from"/> and <paramref name="to"/>.</returns>
        /// <remarks>This is a straight channel-space blend, intended for palette/tint mixing.
        /// It does not convert to a perceptual space such as OKLab.</remarks>
        public static float4 Lerp(float4 from, float4 to, float t)
        {
            float amount = Math.Clamp01(t);
            return new float4(
                Math.Lerp(from.x, to.x, amount),
                Math.Lerp(from.y, to.y, amount),
                Math.Lerp(from.z, to.z, amount),
                Math.Lerp(from.w, to.w, amount));
        }

        /// <summary>
        /// Lightens a color by blending its RGB channels toward white.
        /// </summary>
        /// <param name="color">Source color; RGB channels are clamped to [0, 1]. Alpha is preserved.</param>
        /// <param name="amount">Blend toward white in [0, 1]; 0 returns the color, 1 returns white.</param>
        /// <returns>A lighter copy of <paramref name="color"/> with the same alpha.</returns>
        public static float4 Lighten(float4 color, float amount)
        {
            float t = Math.Clamp01(amount);
            return new float4(
                Math.Clamp01(color.x + (1f - color.x) * t),
                Math.Clamp01(color.y + (1f - color.y) * t),
                Math.Clamp01(color.z + (1f - color.z) * t),
                color.w);
        }

        /// <summary>
        /// Darkens a color by scaling its RGB channels toward black.
        /// </summary>
        /// <param name="color">Source color. Alpha is preserved.</param>
        /// <param name="amount">Darkening amount in [0, 1]; 0 returns the color, 1 returns black.</param>
        /// <returns>A darker copy of <paramref name="color"/> with the same alpha.</returns>
        public static float4 Darken(float4 color, float amount)
        {
            float scale = 1f - Math.Clamp01(amount);
            return new float4(color.x * scale, color.y * scale, color.z * scale, color.w);
        }

        // ------------------------------------------------------------------------------------
        // Color analysis
        // ------------------------------------------------------------------------------------

        /// <summary>
        /// Calculates the perceived luminance of a color using Rec. 709 coefficients.
        /// </summary>
        /// <param name="color">Color to measure; alpha is ignored.</param>
        /// <returns>Relative luminance (<c>0.2126 R + 0.7152 G + 0.0722 B</c>), in [0, 1] for normalized colors.</returns>
        /// <remarks>Matches <c>ShaderMath.Luminance</c> so CPU and shader-side brightness checks agree.</remarks>
        public static float Luminance(float4 color)
        {
            return color.x * 0.2126f + color.y * 0.7152f + color.z * 0.0722f;
        }

        /// <summary>
        /// Chooses a readable foreground color (text, icons) for the given background.
        /// </summary>
        /// <remarks>
        /// Uses <see cref="Luminance"/> and the WCAG 2 relative-luminance threshold of 0.179:
        /// dark backgrounds get the light color and light backgrounds get the dark color, which
        /// maximizes contrast between black and white. Background alpha is ignored; the returned
        /// color is opaque unless overridden.
        /// </remarks>
        /// <param name="background">Background color to contrast against.</param>
        /// <param name="light">Foreground color used on dark backgrounds; defaults to <see cref="White"/>.</param>
        /// <param name="dark">Foreground color used on light backgrounds; defaults to <see cref="Black"/>.</param>
        /// <returns>The selected foreground color.</returns>
        public static float4 ContrastingTextColor(float4 background, float4? light = null, float4? dark = null)
        {
            const float ContrastThreshold = 0.179f;
            return Luminance(background) > ContrastThreshold
                ? dark ?? Black
                : light ?? White;
        }

        private static int HexDigit(char c)
        {
            if (c >= '0' && c <= '9') return c - '0';
            if (c >= 'a' && c <= 'f') return c - 'a' + 10;
            if (c >= 'A' && c <= 'F') return c - 'A' + 10;
            return -1;
        }

        private static int ToByte(float channel)
        {
            return (int)(Math.Clamp01(channel) * 255f + 0.5f);
        }
    }
}
