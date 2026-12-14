//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Components;
using DivisionEngine.Components.SDFs;
using DivisionEngine.Components.SDFs.Effects;
using DivisionEngine.Dsdf;
using DivisionEngine.Editor.Undo;
using DivisionEngine.Projects;
using DivisionEngine.Projects.Assets;
using System.IO;
using System.Threading.Tasks;

namespace DivisionEngine.Editor;

/// <summary>
/// Creates world entities that instance DSDF assets. Shared by the Environment and
/// World windows so both drag-and-drop surfaces and any future "instance" menu create
/// the same component set with the same undo behaviour.
/// </summary>
internal static class DSDFInstancing
{
    /// <summary>
    /// Adds a DSDF instance entity to <paramref name="world"/> (or the active world when
    /// null), loads the asset when necessary, selects the new entity and records the
    /// creation on that world's undo stack.
    /// </summary>
    /// <param name="assetId">DSDF asset GUID.</param>
    /// <param name="world">World to add the entity to.</param>
    /// <param name="position">Optional world-space position for the new transform.</param>
    /// <param name="name">Optional entity name; defaults to the model's display name.</param>
    /// <returns>The new entity ID, or <see cref="uint.MaxValue"/> on failure.</returns>
    public static async Task<uint> InstantiateAsync(string assetId, World? world = null,
        float3? position = null, string? name = null)
    {
        world ??= WorldManager.CurrentWorld;
        if (world == null)
        {
            Debug.Warning("DSDF instance: there is no world to instance the model in.");
            return uint.MaxValue;
        }

        AssetMetadata? metadata = AssetDatabase.GetAssetMetadataByID(assetId);
        if (metadata == null || metadata.Type != AssetType.DSDF)
        {
            Debug.Warning("DSDF instance: the dropped asset is not a DSDF model.");
            return uint.MaxValue;
        }
        if (ProjectManager.AssetManager == null)
        {
            Debug.Warning("DSDF instance: no asset manager is available.");
            return uint.MaxValue;
        }

        DSDFAsset? asset = await ProjectManager.AssetManager.LoadAssetAsync<DSDFAsset>(assetId);
        if (asset == null || asset.Document == null)
        {
            Debug.Warning($"DSDF instance: could not load '{metadata.FileName}'.");
            return uint.MaxValue;
        }

        DsdfDocument document = asset.Document;
        string entityName = string.IsNullOrWhiteSpace(name)
            ? (string.IsNullOrWhiteSpace(document.Metadata.Name)
                ? Path.GetFileNameWithoutExtension(metadata.FileName)
                : document.Metadata.Name)
            : name;

        uint entity = world.CreateTransformEntity(entityName);
        world.AddComponent(entity, new DSDFInstance
        {
            asset = new AssetRef<DSDFAsset>(assetId),
        });

        SDFMaterial material = BuildFallbackMaterial(document);
        world.AddComponent(entity, material);
        world.AddComponent(entity, new Shadows());
        world.AddComponent(entity, new Reflections());
        if (document.Materials.Exists(candidate => candidate.Transmission > 0.001f))
            world.AddComponent(entity, new Refractions());

        if (position is { } point)
        {
            Transform? transform = world.GetComponent<Transform>(entity);
            transform?.position = point;
        }

        var components = world.GetClonedComponents(entity);
        UndoManager.Execute(new AddEntityCommand(entity, components, entityName, world));
        Selection.SelectEntity(entity, world);
        Debug.Info($"DSDF instance: spawned '{metadata.FileName}' as entity {entity} in '{world.Name}'");
        return entity;
    }

    private static SDFMaterial BuildFallbackMaterial(DsdfDocument document)
    {
        SDFMaterial material = new();
        if (document.Materials.Count == 0) return material;

        DsdfMaterial first = document.Materials[0];
        material.albedoColor = first.BaseColor;
        material.metallic = first.Metallic;
        material.roughness = first.Roughness;
        material.specular = first.Specular;
        material.ior = first.Ior;
        return material;
    }
}
