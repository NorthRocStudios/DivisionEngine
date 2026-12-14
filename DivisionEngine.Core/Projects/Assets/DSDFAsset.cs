//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Dsdf;

namespace DivisionEngine.Projects.Assets
{
    /// <summary>
    /// Asset for a DSDF signed-distance scene. The file is parsed into a validated
    /// <see cref="DsdfDocument"/>, which the Geometry Editor and the scene renderer
    /// both consume.
    /// </summary>
    [AssetType(AssetType.DSDF)]
    public class DSDFAsset(AssetMetadata metadata) : Asset(metadata)
    {
        private byte[]? modelData;

        /// <summary>
        /// Raw model file data (OBJ/FBX/GLTF bytes, or the original .dsdf payload).
        /// </summary>
        public byte[]? ModelData => modelData;

        /// <summary>
        /// Parsed DSDF document for <c>.dsdf</c> assets, or null for other SDF files or
        /// when the asset has not loaded yet.
        /// </summary>
        public DsdfDocument? Document { get; private set; }

        /// <summary>Warnings reported while reading the DSDF document.</summary>
        public IReadOnlyList<string> DocumentWarnings { get; private set; } = [];

        public override async Task<bool> LoadAsync()
        {
            if (IsLoaded) return true;

            try
            {
                string fullPath = Path.Combine(AssetDatabase.ProjectPath, RelativePath);
                modelData = await File.ReadAllBytesAsync(fullPath);

                DsdfReadResult result = DsdfReader.Read(modelData);
                Document = result.Document;
                DocumentWarnings = result.Warnings;
                Debug.Info($"DSDF asset loaded: {Metadata.FileName} " +
                           $"({Document.Nodes.Count} nodes, {Document.Materials.Count} materials, " +
                           $"{Document.Controls.Count} controls, form {result.Form})");

                IsLoaded = true;
                return true;
            }
            catch (DsdfFormatException ex)
            {
                Debug.Error($"Invalid DSDF asset {Metadata.FileName}: {ex.Message}");
                modelData = null;
                Document = null;
                DocumentWarnings = [];
                IsLoaded = false;
                return false;
            }
            catch (Exception ex)
            {
                Debug.Error($"Failed to load DSDF model {Metadata.FileName}: {ex.Message}");
                IsLoaded = false;
                return false;
            }
        }

        public override void Unload()
        {
            modelData = null;
            Document = null;
            DocumentWarnings = [];
            IsLoaded = false;
            Debug.Info($"DSDF model unloaded: {Metadata.FileName}");
        }
    }
}
