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
    /// One conservative world-space AABB lobe of a DSDF leaf, used by the per-ray leaf
    /// mask. Mirrored leaves expand into one record per mirror lobe (their geometry is
    /// the union of the primitive and its reflected copies).
    /// </summary>
    public struct DsdfLeafBound
    {
        /// <summary>World-space minimum corner (xyz); w is unused.</summary>
        public float4 Min;
        /// <summary>World-space maximum corner (xyz); w is unused.</summary>
        public float4 Max;
        /// <summary>Leaf ordinal inside its program (0..leafCount-1), i.e. the bit index in the leaf mask.</summary>
        public int LeafIndex;
        /// <summary>Alignment padding.</summary>
        public int Pad0;
        /// <summary>Alignment padding.</summary>
        public int Pad1;
        /// <summary>Alignment padding.</summary>
        public int Pad2;
    }
}