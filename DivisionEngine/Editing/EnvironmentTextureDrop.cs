//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Components.SDFs;
using DivisionEngine.Editor.Systems;
using System;
using System.Reflection;

namespace DivisionEngine.Editor;

/// <summary>
/// Resolves what a texture dropped on the environment window should be assigned to.
/// The drop position is read from the renderer's object ID buffer, then the entity under
/// the pointer is inspected for a material component: an <see cref="SDFTerrainMaterial"/>
/// takes the ground (grass) albedo texture, and an <see cref="SDFMaterial"/> takes its
/// albedo texture.
/// </summary>
internal static class EnvironmentTextureDrop
{
    /// <summary>
    /// The material field a dropped texture fills, along with the entity and component
    /// instance it belongs to. The owning world is carried too, because entity IDs are
    /// world-local and the assignment must target that world explicitly.
    /// </summary>
    /// <param name="World">World that owns the entity and material.</param>
    /// <param name="EntityId">Entity whose material is being edited.</param>
    /// <param name="Material">Material component instance on that entity.</param>
    /// <param name="Field">Texture reference field to assign.</param>
    internal readonly record struct Target(
        World? World,
        uint EntityId,
        IComponent Material,
        FieldInfo Field);

    private static readonly FieldInfo MaterialAlbedoField =
        typeof(SDFMaterial).GetField(nameof(SDFMaterial.albedoMap))!;

    private static readonly FieldInfo TerrainGroundAlbedoField =
        typeof(SDFTerrainMaterial).GetField(nameof(SDFTerrainMaterial.groundAlbedoMap))!;

    /// <summary>
    /// Finds the texture field a dropped texture should fill on an entity, or reports that
    /// the entity has no material the drop can be applied to.
    /// </summary>
    /// <remarks>
    /// A terrain renders through its <see cref="SDFTerrainMaterial"/>; an
    /// <see cref="SDFMaterial"/> on the same entity is only the legacy palette fallback,
    /// so the terrain material wins when both are present.
    /// </remarks>
    /// <param name="entityId">Entity found under the drop position.</param>
    /// <param name="target">Material field that accepts the texture.</param>
    /// <returns>True when the entity owns a material with a texture field.</returns>
    internal static bool TryResolveTarget(uint entityId, out Target target)
        => TryResolveTarget(WorldManager.CurrentWorld, entityId, out target);

    /// <summary>
    /// Finds the texture field a dropped texture should fill on an entity of a specific
    /// world, or reports that the entity has no material the drop can be applied to.
    /// </summary>
    /// <param name="world">World that owns the entity under the drop position.</param>
    /// <param name="entityId">Entity found under the drop position.</param>
    /// <param name="target">Material field that accepts the texture.</param>
    /// <returns>True when the entity owns a material with a texture field.</returns>
    internal static bool TryResolveTarget(World? world, uint entityId, out Target target)
    {
        target = default;

        if (world == null || entityId == uint.MaxValue || !world.EntityExists(entityId)) return false;

        SDFTerrainMaterial? terrainMaterial = world.GetComponent<SDFTerrainMaterial>(entityId);
        if (terrainMaterial != null)
        {
            target = new Target(world, entityId, terrainMaterial, TerrainGroundAlbedoField);
            return true;
        }

        SDFMaterial? material = world.GetComponent<SDFMaterial>(entityId);
        if (material != null)
        {
            target = new Target(world, entityId, material, MaterialAlbedoField);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Reads the entity rendered at one pixel of an object ID buffer.
    /// </summary>
    /// <remarks>
    /// The object ID buffer is stored bottom-up: row 0 is the bottom of the image, so the
    /// screen Y coordinate is flipped before indexing. <paramref name="objectIds"/> is the
    /// renderer's <see cref="Rendering.RenderPipeline.ObjectIDs"/> array, which is only
    /// populated after an ID readback has been requested.
    /// </remarks>
    /// <param name="objectIds">Object ID buffer from the renderer.</param>
    /// <param name="width">Width of the rendered image in pixels.</param>
    /// <param name="height">Height of the rendered image in pixels.</param>
    /// <param name="pixelX">X coordinate on the rendered image, top-left origin.</param>
    /// <param name="pixelY">Y coordinate on the rendered image, top-left origin.</param>
    /// <param name="entityId">Entity whose surface covers the pixel.</param>
    /// <returns>True when a rendered entity covers the pixel.</returns>
    internal static bool TryGetEntityAtPixel(uint2[]? objectIds, int width, int height,
        int pixelX, int pixelY, out uint entityId)
    {
        entityId = uint.MaxValue;
        if (objectIds == null || width <= 0 || height <= 0) return false;
        if (pixelX < 0 || pixelX >= width || pixelY < 0 || pixelY >= height) return false;

        int index = pixelX + (height - 1 - pixelY) * width;
        if (index < 0 || index >= objectIds.Length) return false;

        uint renderedEntity = objectIds[index].y;
        if (renderedEntity == uint.MaxValue) return false;

        entityId = renderedEntity;
        return true;
    }

    /// <summary>
    /// Assigns a texture asset to a resolved target through the same path as a property
    /// edit, so the change is undoable and an open Properties window refreshes.
    /// </summary>
    /// <param name="target">Material field to assign.</param>
    /// <param name="assetId">GUID of the texture asset.</param>
    /// <returns>True when the field accepted the asset.</returns>
    internal static bool Assign(Target target, string assetId)
    {
        if (string.IsNullOrEmpty(assetId)) return false;

        object? value = Activator.CreateInstance(target.Field.FieldType, assetId);
        if (value == null) return false;

        PropertiesWindow.ApplyFieldEditForCustomEditor(target.World, target.EntityId,
            target.Material, target.Field, value);
        PropertiesRefreshSystem.OnFieldChanged(target.World, target.EntityId,
            target.Material.GetType().FullName);
        return true;
    }
}
