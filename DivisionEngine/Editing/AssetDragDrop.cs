//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Avalonia.Input;
using Avalonia.Platform.Storage;
using DivisionEngine.Projects.Assets;
using System;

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
    /// Marker format present on every drag started by the assets window. External
    /// drops use it to distinguish an internal move/assignment from a real import,
    /// even though internal drags also expose a file for Explorer.
    /// </summary>
    public static readonly DataFormat<string> InternalDragFormat =
        DataFormat.CreateStringApplicationFormat("DivisionEngine.InternalDrag");

    /// <summary>
    /// Windows' CFSTR_PREFERREDDROPEFFECT. Telling the drop target that Copy is the
    /// preferred effect makes dragging out to Explorer copy instead of moving the
    /// project's file; internal targets can still return Move from their drop handler.
    /// </summary>
    public static readonly DataFormat<byte[]> PreferredDropEffectFormat =
        DataFormat.CreateBytesPlatformFormat("Preferred DropEffect");

    private static readonly byte[] CopyDropEffect = BitConverter.GetBytes(1u); // DROPEFFECT_COPY

    /// <summary>
    /// Builds the transfer object for a drag started in the assets window. The caller
    /// owns and disposes it.
    /// </summary>
    /// <param name="assetId">GUID for an asset drag, or null for a folder drag</param>
    /// <param name="storageItem">File/folder exposed to external drop targets such as Explorer</param>
    /// <param name="kind">Internal marker value ("asset" or "folder")</param>
    public static DataTransfer CreateDragData(string? assetId, IStorageItem? storageItem, string kind)
    {
        DataTransfer data = new();
        data.Add(DataTransferItem.Create(InternalDragFormat, kind));

        if (!string.IsNullOrEmpty(assetId))
            data.Add(DataTransferItem.Create(AssetIdFormat, assetId));

        if (storageItem != null)
        {
            data.Add(DataTransferItem.Create(DataFormat.File, storageItem));

            // Only Windows understands CFSTR_PREFERREDDROPEFFECT; on other platforms
            // the format would be passed through as an arbitrary MIME type.
            if (OperatingSystem.IsWindows())
                data.Add(DataTransferItem.Create(PreferredDropEffectFormat, CopyDropEffect));
        }

        return data;
    }

    /// <summary>
    /// Builds an asset-only transfer object. Used by tests and as a fallback when the
    /// platform cannot provide a storage item for the file.
    /// </summary>
    public static DataTransfer CreateAssetData(string assetId) =>
        CreateDragData(assetId, null, "asset");

    /// <summary>
    /// Whether a drag payload originated in this assets window (asset or folder drag).
    /// </summary>
    public static bool IsInternalDrag(IDataTransfer? dataTransfer) =>
        dataTransfer?.Contains(InternalDragFormat) == true;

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
