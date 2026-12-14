//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.MathLib;

namespace DivisionEngine.Rendering
{
    /// <summary>
    /// The camera state a temporal pass needs to reproject the previous frame: the basis
    /// rays are generated from, plus the depth range and screen distance.
    /// </summary>
    /// <remarks>
    /// The engine has no velocity buffer. Reconstructing the world position a pixel saw and
    /// projecting it through the previous frame's <see cref="CameraFrame"/> is an exact
    /// reprojection for a static scene, so this is all the temporal denoiser and the TAA
    /// resolve need from the renderer.
    /// </remarks>
    internal struct CameraFrame
    {
        /// <summary>Camera position in world space.</summary>
        public float3 position;

        /// <summary>Camera forward axis (unit length, -Z of the camera transform).</summary>
        public float3 forward;

        /// <summary>Camera right axis (unit length).</summary>
        public float3 right;

        /// <summary>Camera up axis (unit length).</summary>
        public float3 up;

        /// <summary>Distance from the camera to the image plane, 1 / tan(fovY / 2).</summary>
        public float screenDist;

        /// <summary>Width / height of the rendered image.</summary>
        public float aspect;

        /// <summary>Near clip plane.</summary>
        public float nearPlane;

        /// <summary>Far clip plane.</summary>
        public float farPlane;
    }
}
