//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Components;
using DivisionEngine.Components.SDFs;
using DivisionEngine.Editor.Undo;
using DivisionEngine.Projects.Assets;
using DivisionEngine.Rendering;
using System;
using System.Collections.Generic;
using System.Linq;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Headless checks for dropping a texture from the assets window onto an object in
    /// the environment window: resolving the entity from the object ID buffer, choosing
    /// the material field and recording the assignment on the undo stack. Invoked as
    /// <c>DivisionEngine.Editor.exe --cli environmentdroptest</c>.
    /// </summary>
    internal static class EnvironmentDropTest
    {
        private const string TextureId = "texture-drop-guid";
        private static World world = null!;
        private static uint materialEntity;
        private static uint terrainEntity;

        private static int passed;
        private static int failed;

        /// <summary>Runs every environment texture-drop check. Exits 1 when any check fails.</summary>
        public static bool Run(string[] args)
        {
            Console.WriteLine("divisioncli environmentdroptest: environment texture-drop checks");

            try
            {
                world = new World("environment-drop-test");
                WorldManager.SetWorld(world);
                WorldManager.SwitchWorld(world.Name);

                materialEntity = world.CreateEntity("Drop Sphere");
                world.AddComponent(materialEntity, new Transform());
                world.AddComponent(materialEntity, new SDFMaterial());

                terrainEntity = world.CreateEntity("Drop Terrain");
                world.AddComponent(terrainEntity, new Transform());
                world.AddComponent(terrainEntity, new SDFTerrainMaterial());

                Check("SDFMaterial resolves its albedo texture", MaterialAlbedoTarget);
                Check("SDFTerrainMaterial resolves its ground albedo texture", TerrainGroundAlbedoTarget);
                Check("a terrain material is preferred over a legacy SDFMaterial", TerrainWinsOverLegacy);
                Check("an entity without a material is rejected", EntityWithoutMaterialRejected);
                Check("a missing entity is rejected", MissingEntityRejected);
                Check("the object ID buffer maps screen rows bottom-up", ObjectIdMapping);
                Check("the object ID buffer rejects empty and out-of-range pixels", ObjectIdRejectsInvalidPixels);
                Check("assigning a texture updates and undoes the material field", AssignMaterialField);
                Check("assigning a texture updates and undoes the terrain ground field", AssignTerrainField);
                Check("an empty asset id is rejected", EmptyAssetRejected);
                Check("the debug-mode selector lists every implemented shader view", DebugModeSelectorListsEveryShaderView);
                Check("the shot CLI help documents every debug-mode choice", DebugModeHelpMatchesSelector);
            }
            finally
            {
                UndoManager.Clear();
                WorldManager.ClearAllWorlds();
            }

            Console.WriteLine($"environmentdroptest: {passed} passed, {failed} failed");
            DivisionCLI.SetExitCode(failed == 0 ? 0 : 1);
            return true;
        }

        private static void Check(string name, Func<string?> check)
        {
            try
            {
                string? error = check();
                if (error == null)
                {
                    passed++;
                    Console.WriteLine($"  PASS  {name}");
                }
                else
                {
                    failed++;
                    Console.WriteLine($"  FAIL  {name}: {error}");
                }
            }
            catch (Exception ex)
            {
                failed++;
                Console.WriteLine($"  FAIL  {name}: {ex.GetType().Name}: {ex.Message}");
            }
        }

        /// <summary>
        /// The Environment window builds its Debug Mode items from this table. Guard both
        /// the enum and the table so a newly implemented shader view cannot be omitted
        /// from the dropdown again (the old list stopped at mode 9).
        /// </summary>
        private static string? DebugModeSelectorListsEveryShaderView()
        {
            int[] expectedValues = [0, 1, 2, 3, 4, 5, 6, 9, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 33, 34, 35];
            RenderPipeline.DebugModeOption[] options = [.. RenderPipeline.DebugModeOptions];
            int[] actualValues = [.. options.Select(option => (int)option.Mode).OrderBy(value => value)];
            if (!actualValues.SequenceEqual(expectedValues))
                return $"the selector values are [{string.Join(", ", actualValues)}]";

            RenderPipeline.DebugMode[] enumValues = Enum.GetValues<RenderPipeline.DebugMode>();
            if (!enumValues.SequenceEqual(options.Select(option => option.Mode).OrderBy(mode => mode)))
                return "the selector and the DebugMode enum have different values";
            if (options.Any(option => option.Label is "BRDF" or "Specular" or "Diffuse"))
                return "the old separate BRDF/Specular/Diffuse views are still in the selector";
            foreach (string required in new[]
                     {
                         "Light Contribution", "Terrain LOD", "AO Breakdown",
                         "Secondary-ray Diagnostics", "Triplanar UV Weights", "Normal Map Influence",
                     })
            {
                if (!options.Any(option => option.Label == required))
                    return $"missing debug-mode option '{required}'";
            }
            if (options.Any(option => string.IsNullOrWhiteSpace(option.Label)))
                return "a debug-mode option has no label";
            if (options.Select(option => option.Label).Distinct(StringComparer.Ordinal).Count() != options.Length)
                return "two debug-mode options share a label";

            // Grouping only helps if each category's entries stay together in display order.
            HashSet<string> closedCategories = new(StringComparer.Ordinal);
            string? currentCategory = null;
            foreach (RenderPipeline.DebugModeOption option in options)
            {
                if (string.IsNullOrWhiteSpace(option.Category)) return "a debug-mode option has no category";
                if (string.Equals(option.Category, currentCategory, StringComparison.Ordinal)) continue;
                if (!closedCategories.Add(option.Category!))
                    return $"the '{option.Category}' debug-mode category is split up";
                currentCategory = option.Category;
            }
            if (!options.Where(option => option.Category == "Terrain").Any(option => option.Mode == RenderPipeline.DebugMode.TerrainLod))
                return "Terrain LOD is not in the Terrain category";
            return null;
        }

        private static string? DebugModeHelpMatchesSelector()
        {
            if (!CliCommandCatalog.TryFind("shot", out CliCommandInfo shot))
                return "the shot CLI command is missing";
            string help = string.Join("\n", shot.Details);
            foreach (RenderPipeline.DebugModeOption option in RenderPipeline.DebugModeOptions)
            {
                if (!help.Contains(option.Label, StringComparison.Ordinal))
                    return $"shot help does not mention '{option.Label}'";
            }
            if (help.Contains("10 = LOD levels", StringComparison.OrdinalIgnoreCase))
                return "shot help still advertises the retired mode 10";
            foreach (string category in RenderPipeline.DebugModeOptions.Select(option => option.Category).Distinct())
            {
                if (!help.Contains(category + ":", StringComparison.Ordinal))
                    return $"shot help does not show the '{category}' category";
            }
            return null;
        }

        private static string? MaterialAlbedoTarget()
        {
            if (!EnvironmentTextureDrop.TryResolveTarget(materialEntity,
                    out EnvironmentTextureDrop.Target target))
                return "no target was resolved";

            if (target.EntityId != materialEntity) return $"target entity is {target.EntityId}";
            if (target.Material is not SDFMaterial) return $"target material is {target.Material.GetType().Name}";
            if (target.Field != typeof(SDFMaterial).GetField(nameof(SDFMaterial.albedoMap)))
                return $"target field is {target.Field.Name}";
            if (target.Field.FieldType != typeof(AssetRef<TextureAsset>))
                return $"field type is {target.Field.FieldType.Name}";
            return null;
        }

        private static string? TerrainGroundAlbedoTarget()
        {
            if (!EnvironmentTextureDrop.TryResolveTarget(terrainEntity,
                    out EnvironmentTextureDrop.Target target))
                return "no target was resolved";

            if (target.Material is not SDFTerrainMaterial)
                return $"target material is {target.Material.GetType().Name}";
            if (target.Field != typeof(SDFTerrainMaterial).GetField(
                    nameof(SDFTerrainMaterial.groundAlbedoMap)))
                return $"target field is {target.Field.Name}";
            if (target.Field.FieldType != typeof(AssetRef<TextureAsset>))
                return $"field type is {target.Field.FieldType.Name}";
            return null;
        }

        private static string? TerrainWinsOverLegacy()
        {
            uint entity = world.CreateEntity("Terrain With Legacy Material");
            SDFMaterial legacy = new();
            SDFTerrainMaterial terrain = new();
            world.AddComponent(entity, legacy);
            world.AddComponent(entity, terrain);

            if (!EnvironmentTextureDrop.TryResolveTarget(entity,
                    out EnvironmentTextureDrop.Target target))
                return "no target was resolved";
            if (!ReferenceEquals(target.Material, terrain))
                return "the legacy SDFMaterial won over the terrain material";
            if (target.Field.Name != nameof(SDFTerrainMaterial.groundAlbedoMap))
                return $"target field is {target.Field.Name}";

            world.DestroyEntity(entity);
            return null;
        }

        private static string? EntityWithoutMaterialRejected()
        {
            uint entity = world.CreateEntity("No Material");
            world.AddComponent(entity, new Transform());
            try
            {
                return EnvironmentTextureDrop.TryResolveTarget(entity, out _)
                    ? "an entity without a material produced a target"
                    : null;
            }
            finally
            {
                world.DestroyEntity(entity);
            }
        }

        private static string? MissingEntityRejected()
        {
            uint entity = world.CreateEntity("Destroyed");
            world.DestroyEntity(entity);

            if (EnvironmentTextureDrop.TryResolveTarget(entity, out _))
                return "a destroyed entity produced a target";
            if (EnvironmentTextureDrop.TryResolveTarget(uint.MaxValue, out _))
                return "uint.MaxValue produced a target";
            return null;
        }

        private static string? ObjectIdMapping()
        {
            const int width = 4, height = 3;
            uint2[] objectIds = new uint2[width * height];

            // Store each screen pixel's own coordinates plus one as its entity ID. Reading
            // the buffer back through TryGetEntityAtPixel then proves the screen Y flip.
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    objectIds[x + (height - 1 - y) * width] =
                        new uint2(0, (uint)(y * width + x + 1));
                }
            }

            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    uint expected = (uint)(y * width + x + 1);
                    if (!EnvironmentTextureDrop.TryGetEntityAtPixel(objectIds, width, height,
                            x, y, out uint actual))
                        return $"pixel ({x},{y}) did not report an entity";
                    if (actual != expected)
                        return $"pixel ({x},{y}) read entity {actual}, expected {expected}";
                }
            }

            return null;
        }

        private static string? ObjectIdRejectsInvalidPixels()
        {
            const int width = 2, height = 2;
            uint2[] objectIds = new uint2[width * height];
            objectIds[0] = new uint2(0, uint.MaxValue);

            if (EnvironmentTextureDrop.TryGetEntityAtPixel(objectIds, width, height, 0, height - 1, out _))
                return "an empty object ID pixel produced an entity";
            if (EnvironmentTextureDrop.TryGetEntityAtPixel(null, width, height, 0, 0, out _))
                return "a null buffer produced an entity";
            if (EnvironmentTextureDrop.TryGetEntityAtPixel(objectIds, 0, height, 0, 0, out _))
                return "a zero-width buffer produced an entity";
            if (EnvironmentTextureDrop.TryGetEntityAtPixel(objectIds, width, height, -1, 0, out _))
                return "a negative X coordinate produced an entity";
            if (EnvironmentTextureDrop.TryGetEntityAtPixel(objectIds, width, height, width, 0, out _))
                return "an out-of-range X coordinate produced an entity";
            if (EnvironmentTextureDrop.TryGetEntityAtPixel(objectIds, width, height, 0, height, out _))
                return "an out-of-range Y coordinate produced an entity";
            return null;
        }

        private static string? AssignMaterialField()
        {
            if (!EnvironmentTextureDrop.TryResolveTarget(materialEntity,
                    out EnvironmentTextureDrop.Target target))
                return "no target was resolved";

            SDFMaterial material = (SDFMaterial)target.Material;
            UndoManager.Clear();

            if (!EnvironmentTextureDrop.Assign(target, TextureId))
                return "assigning the texture returned false";
            if (material.albedoMap.ID != TextureId)
                return $"albedo map is '{material.albedoMap.ID}'";
            if (material.albedoMap.ExpectedType != AssetType.Texture)
                return $"albedo map expects {material.albedoMap.ExpectedType}";

            UndoManager.Undo();
            if (!string.IsNullOrEmpty(material.albedoMap.ID))
                return $"undo left albedo map as '{material.albedoMap.ID}'";

            UndoManager.Redo();
            if (material.albedoMap.ID != TextureId)
                return $"redo left albedo map as '{material.albedoMap.ID}'";

            UndoManager.Undo();
            return null;
        }

        private static string? AssignTerrainField()
        {
            if (!EnvironmentTextureDrop.TryResolveTarget(terrainEntity,
                    out EnvironmentTextureDrop.Target target))
                return "no target was resolved";

            SDFTerrainMaterial material = (SDFTerrainMaterial)target.Material;
            UndoManager.Clear();

            if (!EnvironmentTextureDrop.Assign(target, TextureId))
                return "assigning the texture returned false";
            if (material.groundAlbedoMap.ID != TextureId)
                return $"ground albedo map is '{material.groundAlbedoMap.ID}'";

            UndoManager.Undo();
            if (!string.IsNullOrEmpty(material.groundAlbedoMap.ID))
                return $"undo left ground albedo map as '{material.groundAlbedoMap.ID}'";
            return null;
        }

        private static string? EmptyAssetRejected()
        {
            if (!EnvironmentTextureDrop.TryResolveTarget(materialEntity,
                    out EnvironmentTextureDrop.Target target))
                return "no target was resolved";

            SDFMaterial material = (SDFMaterial)target.Material;
            UndoManager.Clear();

            if (EnvironmentTextureDrop.Assign(target, string.Empty))
                return "an empty asset id was accepted";
            if (!string.IsNullOrEmpty(material.albedoMap.ID))
                return "the material changed for an empty asset id";
            if (UndoManager.CanUndo)
                return "an empty asset id left an undo entry";
            return null;
        }
    }
}
