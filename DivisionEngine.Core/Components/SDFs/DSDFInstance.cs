//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Components.FieldAttributes;
using DivisionEngine.Projects.Assets;

namespace DivisionEngine.Components.SDFs
{
    /// <summary>
    /// Instances a DSDF model asset in a world. The document's graph is evaluated by the
    /// scene renderer in the entity's local space.
    /// </summary>
    public class DSDFInstance : IComponent
    {
        /// <summary>DSDF model asset instanced by this entity.</summary>
        [Tooltip("DSDF model asset instanced by this entity")]
        public AssetRef<DSDFAsset> asset = default;

        public IComponent Clone() => new DSDFInstance
        {
            asset = asset,
        };
    }
}
