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
    /// Shared shader helpers for the procedural sky: the soft-edged, limb-darkened sun disc.
    /// The atmosphere itself is integrated by the Hillaire LUT shaders in
    /// <c>DivisionEngine.Rendering.Atmosphere</c>.
    /// </summary>
    public static class AtmosphereMath
    {
        /// <summary>
        /// Soft-edged sun disc with simple limb darkening (darker toward the edge).
        /// </summary>
        /// <param name="rayDir">View ray direction</param>
        /// <param name="lightDir">Direction toward the sun</param>
        /// <param name="angularRadius">Sun angular radius in radians</param>
        /// <param name="falloff">Soft edge width in radians</param>
        /// <returns>Disc intensity in the range [0, 1]</returns>
        public static float LimbDarkenedSun(float3 rayDir, float3 lightDir, float angularRadius, float falloff)
        {
            float cosAngle = math.clamp(math.dot(rayDir, lightDir), -1f, 1f);
            float angle = math.acos(cosAngle);
            float radius = math.max(angularRadius, 1e-4f);
            float soft = math.max(falloff, 1e-4f);
            if (angle > radius + soft) return 0f;

            float edge = math.saturate((radius + soft - angle) / soft);
            float normalized = math.saturate(1f - (angle * angle) / (radius * radius));
            float limb = 0.35f + 0.65f * math.sqrt(normalized);
            return edge * limb;
        }
    }
}
