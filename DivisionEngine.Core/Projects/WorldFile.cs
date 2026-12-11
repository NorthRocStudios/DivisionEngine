//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
namespace DivisionEngine.Projects
{
    /// <summary>
    /// The project asset file a live world belongs to, and the version of the world
    /// that file is known to contain. A world without one has never been saved.
    /// </summary>
    public sealed class WorldFile
    {
        /// <summary>
        /// Path of the world file relative to the project folder, for example
        /// <c>Assets\Worlds\default.wld</c>.
        /// </summary>
        public string RelativePath { get; set; } = string.Empty;

        /// <summary>
        /// GUID of the asset database entry for the file, or null when the database has
        /// not registered it yet.
        /// </summary>
        public string? AssetId { get; set; }

        /// <summary>
        /// Fingerprint of the serialized world as it was last loaded or saved. Comparing
        /// it with the live world is how the editor decides a world needs saving.
        /// </summary>
        public string SavedVersion { get; set; } = string.Empty;

        /// <summary>Creates an independent copy of this file record.</summary>
        public WorldFile Clone() => new()
        {
            RelativePath = RelativePath,
            AssetId = AssetId,
            SavedVersion = SavedVersion,
        };
    }
}
