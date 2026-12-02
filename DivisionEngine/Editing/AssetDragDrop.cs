//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Avalonia.Input;
using DivisionEngine.Projects.Assets;

namespace DivisionEngine.Editor;

/// <summary>
/// Shared drag-and-drop payload helpers for asset cards. The payload is a custom
/// application string format rather than an in-process object format: Avalonia's
/// Windows backend serializes drag data through OLE, and in-process formats are
/// deliberately not marshalled across that boundary. A string format works for
/// drags inside one window, between dock tabs and into floating windows.
/// </summary>
internal static class AssetDragDrop
{
    /// <summary>Format carrying the GUID of the dragged asset.</summary>
    public static readonly DataFormat<string> AssetIdFormat =
        DataFormat.CreateStringApplicationFormat("DivisionEngine.AssetId");

    /// <summary>
    /// Builds the transfer object for an asset drag. The caller owns and disposes it.
    /// </summary>
    public static DataTransfer CreateAssetData(string assetId)
    {
        DataTransfer data = new();
        data.Add(DataTransferItem.Create(AssetIdFormat, assetId));
        return data;
    }

    /// <summary>
    /// Reads the asset GUID from a drag payload, or null when this is not an asset drag.
    /// </summary>
    public static string? GetAssetId(IDataTransfer? dataTransfer)
    {
        if (dataTransfer == null) return null;

        string? assetId = dataTransfer.TryGetValue(AssetIdFormat);
        return string.IsNullOrEmpty(assetId) ? null : assetId;
    }

    /// <summary>
    /// Whether an asset of <paramref name="assetType"/> can be assigned to a field expecting
    /// <paramref name="expectedType"/>. An untyped <see cref="AssetRef"/> accepts any asset.
    /// </summary>
    public static bool IsCompatible(AssetType assetType, AssetType expectedType) =>
        assetType != AssetType.None && (expectedType == AssetType.None || assetType == expectedType);

    /// <summary>
    /// Resolves a drag payload to an existing asset that is compatible with a field.
    /// </summary>
    public static bool TryGetCompatibleAsset(IDataTransfer? dataTransfer, AssetType expectedType,
        out AssetMetadata? metadata)
    {
        metadata = null;

        string? assetId = GetAssetId(dataTransfer);
        if (assetId == null) return false;

        AssetMetadata? asset = AssetDatabase.GetAssetMetadataByID(assetId);
        if (asset == null || !IsCompatible(asset.Type, expectedType)) return false;

        metadata = asset;
        return true;
    }
}
