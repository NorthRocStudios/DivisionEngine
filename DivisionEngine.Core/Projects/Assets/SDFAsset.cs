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
    /// Asset for a signed-distance shape. <c>.dsdf</c> files are parsed into a validated
    /// <see cref="DsdfDocument"/>; other SDF extensions are kept as raw bytes for tools
    /// that consume the model data directly.
    /// </summary>
    [AssetType(AssetType.SDF)]
    public class SDFAsset(AssetMetadata metadata) : Asset(metadata)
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

                if (string.Equals(Path.GetExtension(Metadata.FileName), ".dsdf", StringComparison.OrdinalIgnoreCase))
                {
                    DsdfReadResult result = DsdfReader.Read(modelData);
                    Document = result.Document;
                    DocumentWarnings = result.Warnings;
                    Debug.Info($"DSDF asset loaded: {Metadata.FileName} " +
                               $"({Document.Nodes.Count} nodes, {Document.Materials.Count} materials, " +
                               $"{Document.Controls.Count} controls, form {result.Form})");
                }
                else
                {
                    Debug.Info($"SDF model loaded: {Metadata.FileName} ({modelData.Length} bytes)");
                }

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
                Debug.Error($"Failed to load SDF model {Metadata.FileName}: {ex.Message}");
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
            Debug.Info($"SDF model unloaded: {Metadata.FileName}");
        }
    }
}
