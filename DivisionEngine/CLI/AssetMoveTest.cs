//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Avalonia.Input;
using DivisionEngine.Components.SDFs;
using DivisionEngine.Projects;
using DivisionEngine.Projects.Assets;
using SkiaSharp;
using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Headless checks for moving assets between folders: GUID preservation, import
    /// settings, in-memory/database metadata consistency and cached asset paths.
    /// Invoked as <c>DivisionEngine.Editor.exe --cli assettest</c>.
    /// </summary>
    internal static class AssetMoveTest
    {
        private static int passed;
        private static int failed;

        private static string testRoot = string.Empty;
        private static string projectDirectory = string.Empty;
        private static string assetsDirectory = string.Empty;
        private static string texturesDirectory = string.Empty;
        private static string movedDirectory = string.Empty;
        private static string audioDirectory = string.Empty;

        private static string textureId = string.Empty;
        private static string collisionId = string.Empty;
        private static string audioId = string.Empty;
        private static string materialId = string.Empty;
        private static string movedCollisionId = string.Empty;

        // Autosave on project close would write a world asset into the test project and
        // change the asset inventory this suite checks.
        private static bool previousAutoSave = true;

        /// <summary>Runs every asset-move check. Exits 1 when any check fails.</summary>
        public static bool Run(string[] args)
        {
            Console.WriteLine("divisioncli assettest: asset move and drag payload checks");

            try
            {
                if (!Setup())
                {
                    Console.Error.WriteLine("assettest: setup failed, no checks were run.");
                    DivisionCLI.SetExitCode(1);
                    return true;
                }

                Check("drag payload round-trips an asset GUID", DragPayloadRoundTrip);
                Check("drag payload handles an empty transfer", DragPayloadEmpty);
                Check("asset type filter matches field types", AssetTypeFilter);
                Check("export staging hides engine metadata", ExportStagingHidesMetadata);
                Check("import names avoid overwriting files", ImportNamesAvoidOverwrites);
                Check("project imports every test asset", ProjectImported);
                Check("import settings are stored on disk", ImportSettingsPersistedBeforeMove);

                Check("move reports success and relocates the file", MoveRelocatesFile);
                Check("move preserves the GUID and metadata object", MovePreservesGuid);
                Check("move updates the relative path and destination folder", MoveUpdatesDatabaseFolders);
                Check("move keeps import settings in memory", MoveKeepsImportSettings);
                Check("move writes consistent metadata files", MoveWritesMetadata);
                Check("move keeps cached assets loadable", MoveKeepsCachedAssetUsable);
                Check("refresh after move does not duplicate the GUID", RefreshAfterMoveIsStable);

                Check("move refuses to overwrite an existing asset", ConflictIsRejected);
                Check("move refuses destinations outside Assets", OutsideAssetsIsRejected);
                Check("move to the current folder is a no-op", SameFolderIsNoOp);

                Check("moving audio and materials preserves their GUIDs", MoveMoreAssetTypes);
                Check("rename refuses a name that already exists", RenameConflictIsRejected);
                Check("rename preserves texture GUID and import settings", RenameTexturePreservesMetadata);
                Check("rename preserves audio GUID and type", RenameAudioPreservesMetadata);
                Check("folder rename remaps every asset path", RenameFolderPreservesAssets);
                Check("rename preserves script GUID and compile target", RenameScriptPreservesMetadata);
                Check("metadata survives a project close and reopen", ProjectReopenKeepsMetadata);

                Console.WriteLine($"assettest: {passed} passed, {failed} failed");
                DivisionCLI.SetExitCode(failed == 0 ? 0 : 1);
                return true;
            }
            finally
            {
                Teardown();
            }
        }

        private static void Check(string name, Func<bool> check)
        {
            try
            {
                if (check())
                {
                    passed++;
                    Console.WriteLine($"  PASS  {name}");
                }
                else
                {
                    failed++;
                    Console.WriteLine($"  FAIL  {name}");
                }
            }
            catch (Exception ex)
            {
                failed++;
                Console.WriteLine($"  FAIL  {name} ({ex.GetType().Name}: {ex.Message})");
            }
        }

        #region setup

        private static bool Setup()
        {
            try
            {
                testRoot = Path.Combine(Path.GetTempPath(),
                    $"DivisionEngineAssetMoveTest_{Guid.NewGuid():N}");
                projectDirectory = Path.Combine(testRoot, "AssetMoveTest");
                assetsDirectory = Path.Combine(projectDirectory, "Assets");
                texturesDirectory = Path.Combine(assetsDirectory, "Textures");
                audioDirectory = Path.Combine(assetsDirectory, "Audio");
                movedDirectory = Path.Combine(assetsDirectory, "Moved");
                string materialsDirectory = Path.Combine(assetsDirectory, "Materials");

                Directory.CreateDirectory(texturesDirectory);
                Directory.CreateDirectory(audioDirectory);
                Directory.CreateDirectory(movedDirectory);
                Directory.CreateDirectory(materialsDirectory);

                File.WriteAllText(Path.Combine(projectDirectory, "AssetMoveTest.divp"),
                    "{\n  \"Name\": \"AssetMoveTest\",\n  \"Version\": \"1.0.0\"\n}\n");

                WritePng(Path.Combine(texturesDirectory, "checker.png"));
                WritePng(Path.Combine(texturesDirectory, "collision.png"), red: 0);
                WritePng(Path.Combine(movedDirectory, "collision.png"), red: 255);
                File.WriteAllBytes(Path.Combine(audioDirectory, "beep.wav"),
                    [0x52, 0x49, 0x46, 0x46, 0x00, 0x00, 0x00, 0x00, 0x57, 0x41, 0x56, 0x45]);
                File.WriteAllText(Path.Combine(materialsDirectory, "thing.mat"),
                    "{\n  \"roughness\": 0.5\n}\n");

                previousAutoSave = DivisionEngine.Editor.Settings.EditorSettings.Instance.AutoSave;
                DivisionEngine.Editor.Settings.EditorSettings.Instance.AutoSave = false;

                if (!ProjectManager.LoadProject(projectDirectory))
                {
                    Console.Error.WriteLine($"assettest: ProjectManager.LoadProject failed for '{projectDirectory}'.");
                    return false;
                }

                // Keep the background watcher out of this deterministic test: every refresh
                // the test needs is performed explicitly below.
                AssetDatabase.StopFileWatcher();

                textureId = FindId(Path.Combine("Textures", "checker.png"));
                collisionId = FindId(Path.Combine("Textures", "collision.png"));
                audioId = FindId(Path.Combine("Audio", "beep.wav"));
                materialId = FindId(Path.Combine("Materials", "thing.mat"));
                movedCollisionId = FindId(Path.Combine("Moved", "collision.png"));

                if (textureId.Length == 0 || collisionId.Length == 0 || audioId.Length == 0 ||
                    materialId.Length == 0 || movedCollisionId.Length == 0)
                {
                    Console.Error.WriteLine("assettest: one or more test assets were not imported. " +
                        $"texture='{textureId}' collision='{collisionId}' audio='{audioId}' " +
                        $"material='{materialId}' movedCollision='{movedCollisionId}'");
                    foreach (AssetMetadata asset in AssetDatabase.GetAllAssets())
                        Console.Error.WriteLine($"  imported: '{asset.RelativePath}' ({asset.Type}) {asset.ID}");
                    return false;
                }

                AssetMetadata? texture = AssetDatabase.GetAssetMetadataByID(textureId);
                if (texture == null) return false;

                texture.CustomProperties["Sampling"] = "Point";
                texture.CustomProperties["TextureType"] = "Cubemap";
                texture.CustomProperties["MaxMipmap"] = 7;
                texture.Tags.Add("move-test-tag");
                AssetDatabase.SaveAll();

                // Warm the asset manager before the move so the test proves a cached asset
                // follows its metadata to the new folder.
                return ProjectManager.AssetManager!
                    .LoadAssetAsync<TextureAsset>(textureId)
                    .GetAwaiter().GetResult() != null;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"assettest: setup threw: {ex}");
                return false;
            }
        }

        private static void Teardown()
        {
            try
            {
                if (ProjectManager.IsCurrentLoaded) ProjectManager.CloseProject();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"assettest: project cleanup failed: {ex.Message}");
            }

            DivisionEngine.Editor.Settings.EditorSettings.Instance.AutoSave = previousAutoSave;

            if (testRoot.Length == 0) return;

            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    if (Directory.Exists(testRoot)) Directory.Delete(testRoot, recursive: true);
                    return;
                }
                catch (Exception ex) when (attempt < 2)
                {
                    Console.Error.WriteLine($"assettest: could not delete temp project yet ({ex.Message}); retrying.");
                    Thread.Sleep(250);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"assettest: could not delete temp project '{testRoot}': {ex.Message}");
                }
            }
        }

        private static string FindId(string fileName)
        {
            AssetMetadata? asset = AssetDatabase.GetAllAssets()
                .FirstOrDefault(candidate => string.Equals(
                    candidate.RelativePath.Replace('/', '\\'),
                    Path.Combine("Assets", fileName).Replace('/', '\\'),
                    StringComparison.OrdinalIgnoreCase));
            return asset?.ID ?? string.Empty;
        }

        private static void WritePng(string path, byte red = 128)
        {
            using SKBitmap bitmap = new(new SKImageInfo(4, 4, SKColorType.Rgba8888, SKAlphaType.Opaque));
            bitmap.Erase(new SKColor(red, 64, 32, 255));
            using SKImage image = SKImage.FromBitmap(bitmap);
            using SKData data = image.Encode(SKEncodedImageFormat.Png, 100);
            using FileStream stream = File.Create(path);
            data.SaveTo(stream);
        }

        #endregion

        #region drag payload

        private static bool DragPayloadRoundTrip()
        {
            DataTransfer data = AssetDragDrop.CreateAssetData("asset-guid-123");
            try
            {
                return AssetDragDrop.GetAssetId(data) == "asset-guid-123";
            }
            finally
            {
                ((IDisposable)data).Dispose();
            }
        }

        private static bool DragPayloadEmpty()
        {
            DataTransfer data = new();
            try
            {
                return AssetDragDrop.GetAssetId(data) == null && AssetDragDrop.GetAssetId(null) == null;
            }
            finally
            {
                ((IDisposable)data).Dispose();
            }
        }

        private static bool AssetTypeFilter() =>
            AssetDragDrop.IsCompatible(AssetType.Texture, AssetType.Texture) &&
            AssetDragDrop.IsCompatible(AssetType.Audio, AssetType.Audio) &&
            AssetDragDrop.IsCompatible(AssetType.Material, AssetType.None) &&
            !AssetDragDrop.IsCompatible(AssetType.Texture, AssetType.Audio) &&
            !AssetDragDrop.IsCompatible(AssetType.None, AssetType.Texture);

        private static bool ExportStagingHidesMetadata()
        {
            string sourceDirectory = Path.Combine(assetsDirectory, "StagingSource");
            Directory.CreateDirectory(sourceDirectory);
            File.WriteAllText(Path.Combine(sourceDirectory, "keep.txt"), "keep");
            File.WriteAllText(Path.Combine(sourceDirectory, "skip.divmeta"), "skip");

            AssetExportStage stage = AssetExportStage.CreateAsync(sourceDirectory, isFolder: true)
                .GetAwaiter().GetResult();

            bool disposed = false;
            try
            {
                if (stage.StagedPath == null) return false;

                string stagedDirectory = stage.StagedPath;
                string stagingRoot = Path.GetDirectoryName(stagedDirectory) ?? string.Empty;

                bool correctContents =
                    File.Exists(Path.Combine(stagedDirectory, "keep.txt")) &&
                    !File.Exists(Path.Combine(stagedDirectory, "skip.divmeta")) &&
                    File.Exists(Path.Combine(sourceDirectory, "keep.txt"));

                stage.Dispose();
                disposed = true;
                return correctContents && stagingRoot.Length > 0 && !Directory.Exists(stagingRoot);
            }
            finally
            {
                if (!disposed) stage.Dispose();
                if (Directory.Exists(sourceDirectory)) Directory.Delete(sourceDirectory, recursive: true);
            }
        }

        private static bool ImportNamesAvoidOverwrites()
        {
            string directory = Path.Combine(testRoot, "unique-name-test");
            Directory.CreateDirectory(directory);

            string first = AssetImport.GetUniquePath(directory, "file.png", isDirectory: false);
            File.WriteAllText(first, "first");
            string second = AssetImport.GetUniquePath(directory, "file.png", isDirectory: false);

            return Path.GetFileName(first) == "file.png" &&
                Path.GetFileName(second) == "file (1).png";
        }

        #endregion

        #region database checks

        private static bool ProjectImported() =>
            AssetDatabase.GetAllAssets().Count() == 5 &&
            AssetDatabase.GetAssetMetadataByID(textureId)?.Type == AssetType.Texture &&
            AssetDatabase.GetAssetMetadataByID(audioId)?.Type == AssetType.Audio &&
            AssetDatabase.GetAssetMetadataByID(materialId)?.Type == AssetType.Material;

        private static bool ImportSettingsPersistedBeforeMove()
        {
            AssetMetadata? texture = AssetDatabase.GetAssetMetadataByID(textureId);
            if (texture == null) return false;

            using JsonDocument metadata = ReadFolderMetadata(Path.Combine(texturesDirectory, "Textures.divmeta"));
            if (!TryGetAsset(metadata.RootElement, "checker.png", out JsonElement asset)) return false;

            return asset.GetProperty("ID").GetString() == textureId &&
                asset.GetProperty("CustomProperties").GetProperty("Sampling").GetString() == "Point" &&
                asset.GetProperty("CustomProperties").GetProperty("MaxMipmap").GetInt32() == 7 &&
                asset.GetProperty("CustomProperties").GetProperty("TextureType").GetString() == "Cubemap";
        }

        private static bool MoveRelocatesFile()
        {
            string oldPath = Path.Combine(texturesDirectory, "checker.png");
            string newPath = Path.Combine(movedDirectory, "checker.png");

            AssetMoveResult result = AssetDatabase.MoveAsset(textureId, movedDirectory);
            return result.Success && result.Moved &&
                !File.Exists(oldPath) &&
                File.Exists(newPath);
        }

        private static bool MovePreservesGuid()
        {
            AssetMetadata? texture = AssetDatabase.GetAssetMetadataByID(textureId);
            return texture != null &&
                texture.ID == textureId &&
                texture.FileName == "checker.png" &&
                texture.Type == AssetType.Texture;
        }

        private static bool MoveUpdatesDatabaseFolders()
        {
            AssetMetadata? texture = AssetDatabase.GetAssetMetadataByID(textureId);
            if (texture == null) return false;

            string texturesKey = AssetDatabase.GetProjectRelativePath(texturesDirectory);
            string movedKey = AssetDatabase.GetProjectRelativePath(movedDirectory);

            return texture.RelativePath == Path.Combine(movedKey, "checker.png") &&
                !AssetDatabase.Folders[texturesKey].Assets.ContainsKey("checker.png") &&
                AssetDatabase.Folders[movedKey].Assets.TryGetValue("checker.png", out AssetMetadata? moved) &&
                ReferenceEquals(moved, texture) &&
                AssetDatabase.GetAllAssets().Count() == 5;
        }

        private static bool MoveKeepsImportSettings()
        {
            AssetMetadata? texture = AssetDatabase.GetAssetMetadataByID(textureId);
            return texture != null &&
                texture.CustomProperties.TryGetValue("Sampling", out object? sampling) &&
                sampling.ToString() == "Point" &&
                texture.CustomProperties.TryGetValue("TextureType", out object? texType) &&
                texType.ToString() == "Cubemap" &&
                texture.CustomProperties.TryGetValue("MaxMipmap", out object? mip) &&
                mip.ToString() == "7" &&
                texture.Tags.Contains("move-test-tag");
        }

        private static bool MoveWritesMetadata()
        {
            using JsonDocument oldMetadata = ReadFolderMetadata(Path.Combine(texturesDirectory, "Textures.divmeta"));
            using JsonDocument newMetadata = ReadFolderMetadata(Path.Combine(movedDirectory, "Moved.divmeta"));

            if (TryGetAsset(oldMetadata.RootElement, "checker.png", out _)) return false;
            if (!TryGetAsset(newMetadata.RootElement, "checker.png", out JsonElement moved)) return false;

            return moved.GetProperty("ID").GetString() == textureId &&
                moved.GetProperty("RelativePath").GetString() ==
                    AssetDatabase.GetProjectRelativePath(Path.Combine(movedDirectory, "checker.png")) &&
                moved.GetProperty("CustomProperties").GetProperty("Sampling").GetString() == "Point" &&
                moved.GetProperty("CustomProperties").GetProperty("MaxMipmap").GetInt32() == 7;
        }

        private static bool MoveKeepsCachedAssetUsable()
        {
            SDFMaterial material = new() { albedoMap = new AssetRef<TextureAsset>(textureId) };
            TextureAsset? texture = ProjectManager.AssetManager?.Get<TextureAsset>(textureId);
            if (texture == null) return false;

            string expectedRelativePath = AssetDatabase.GetProjectRelativePath(
                Path.Combine(movedDirectory, "checker.png"));

            (uint[] pixels, int width, int height) = texture.GetPixelData();

            return material.albedoMap.ID == textureId &&
                material.albedoMap.IsLoaded &&
                ReferenceEquals(material.albedoMap.LoadedAsset, texture) &&
                texture.RelativePath == expectedRelativePath &&
                width == 4 && height == 4 && pixels.Length == 16 &&
                pixels.All(pixel => ((pixel >> 16) & 0xFF) == 64);
        }

        private static bool RefreshAfterMoveIsStable()
        {
            AssetDatabase.RefreshFolder(texturesDirectory);
            AssetDatabase.RefreshFolder(movedDirectory);

            AssetMetadata? texture = AssetDatabase.GetAssetMetadataByID(textureId);
            if (texture == null) return false;

            string texturesKey = AssetDatabase.GetProjectRelativePath(texturesDirectory);
            string movedKey = AssetDatabase.GetProjectRelativePath(movedDirectory);

            return AssetDatabase.GetAllAssets().Count() == 5 &&
                TextureCount(textureId) == 1 &&
                texture.RelativePath == AssetDatabase.GetProjectRelativePath(
                    Path.Combine(movedDirectory, "checker.png")) &&
                texture.CustomProperties.TryGetValue("Sampling", out object? sampling) &&
                sampling.ToString() == "Point" &&
                !AssetDatabase.Folders[texturesKey].Assets.ContainsKey("checker.png") &&
                AssetDatabase.Folders[movedKey].Assets.ContainsKey("checker.png");
        }

        private static int TextureCount(string id) =>
            AssetDatabase.GetAllAssets().Count(asset => asset.ID == id);

        private static bool ConflictIsRejected()
        {
            string sourcePath = Path.Combine(texturesDirectory, "collision.png");
            string destinationPath = Path.Combine(movedDirectory, "collision.png");
            byte[] before = File.ReadAllBytes(destinationPath);

            AssetMoveResult result = AssetDatabase.MoveAsset(collisionId, movedDirectory);

            AssetMetadata? collision = AssetDatabase.GetAssetMetadataByID(collisionId);
            return !result.Success && result.Moved == false &&
                result.Error != null && result.Error.Contains("already exists", StringComparison.OrdinalIgnoreCase) &&
                File.Exists(sourcePath) &&
                File.ReadAllBytes(destinationPath).SequenceEqual(before) &&
                collision != null &&
                collision.RelativePath == AssetDatabase.GetProjectRelativePath(sourcePath) &&
                AssetDatabase.GetAssetMetadataByID(movedCollisionId)?.RelativePath ==
                    AssetDatabase.GetProjectRelativePath(destinationPath);
        }

        private static bool OutsideAssetsIsRejected()
        {
            string outside = Path.Combine(projectDirectory, "OutsideAssets");
            Directory.CreateDirectory(outside);
            string sourcePath = Path.Combine(audioDirectory, "beep.wav");

            AssetMoveResult result = AssetDatabase.MoveAsset(audioId, outside);

            AssetMetadata? audio = AssetDatabase.GetAssetMetadataByID(audioId);
            return !result.Success && result.Moved == false &&
                result.Error != null && result.Error.Contains("Assets folder", StringComparison.OrdinalIgnoreCase) &&
                File.Exists(sourcePath) &&
                audio != null &&
                audio.RelativePath == AssetDatabase.GetProjectRelativePath(sourcePath);
        }

        private static bool SameFolderIsNoOp()
        {
            string sourcePath = Path.Combine(audioDirectory, "beep.wav");
            AssetMoveResult result = AssetDatabase.MoveAsset(audioId, audioDirectory);

            return result.Success && !result.Moved &&
                File.Exists(sourcePath) &&
                AssetDatabase.GetAssetMetadataByID(audioId)?.RelativePath ==
                    AssetDatabase.GetProjectRelativePath(sourcePath);
        }

        private static bool MoveMoreAssetTypes()
        {
            string soundsDirectory = Path.Combine(movedDirectory, "Sounds");
            Directory.CreateDirectory(soundsDirectory);

            AssetMoveResult audioResult = AssetDatabase.MoveAsset(audioId, soundsDirectory);
            AssetMoveResult materialResult = AssetDatabase.MoveAsset(materialId, movedDirectory);

            AssetMetadata? audio = AssetDatabase.GetAssetMetadataByID(audioId);
            AssetMetadata? material = AssetDatabase.GetAssetMetadataByID(materialId);

            return audioResult.Success && audioResult.Moved &&
                materialResult.Success && materialResult.Moved &&
                audio != null && material != null &&
                audio.ID == audioId && audio.Type == AssetType.Audio &&
                audio.RelativePath == AssetDatabase.GetProjectRelativePath(
                    Path.Combine(soundsDirectory, "beep.wav")) &&
                material.ID == materialId && material.Type == AssetType.Material &&
                material.RelativePath == AssetDatabase.GetProjectRelativePath(
                    Path.Combine(movedDirectory, "thing.mat")) &&
                AssetDatabase.GetAllAssets().Count() == 5;
        }

        private static bool RenameConflictIsRejected()
        {
            string sourcePath = Path.Combine(movedDirectory, "checker.png");

            AssetRenameResult result = AssetDatabase.RenameAsset(textureId, "collision.png");

            AssetMetadata? texture = AssetDatabase.GetAssetMetadataByID(textureId);
            return !result.Success &&
                result.Error != null && result.Error.Contains("already exists", StringComparison.OrdinalIgnoreCase) &&
                File.Exists(sourcePath) &&
                texture != null &&
                texture.RelativePath == AssetDatabase.GetProjectRelativePath(sourcePath);
        }

        private static bool RenameTexturePreservesMetadata()
        {
            string oldPath = Path.Combine(movedDirectory, "checker.png");
            string newPath = Path.Combine(movedDirectory, "renamed-checker.png");
            bool eventFired = false;

            void OnRenamed(string assetId)
            {
                if (assetId == textureId) eventFired = true;
            }

            AssetDatabase.AssetRenamed += OnRenamed;
            AssetRenameResult result;
            try { result = AssetDatabase.RenameAsset(textureId, "renamed-checker.png"); }
            finally { AssetDatabase.AssetRenamed -= OnRenamed; }

            AssetMetadata? texture = AssetDatabase.GetAssetMetadataByID(textureId);
            TextureAsset? cached = ProjectManager.AssetManager?.Get<TextureAsset>(textureId);
            if (texture == null || cached == null) return false;

            using JsonDocument metadata = ReadFolderMetadata(Path.Combine(movedDirectory, "Moved.divmeta"));
            bool metadataUpdated =
                !TryGetAsset(metadata.RootElement, "checker.png", out _) &&
                TryGetAsset(metadata.RootElement, "renamed-checker.png", out JsonElement renamed) &&
                renamed.GetProperty("ID").GetString() == textureId &&
                renamed.GetProperty("CustomProperties").GetProperty("Sampling").GetString() == "Point";

            (uint[] pixels, int width, int height) = cached.GetPixelData();

            return result.Success && eventFired &&
                !File.Exists(oldPath) && File.Exists(newPath) &&
                texture.ID == textureId &&
                texture.FileName == "renamed-checker.png" &&
                texture.RelativePath == AssetDatabase.GetProjectRelativePath(newPath) &&
                texture.CustomProperties.TryGetValue("Sampling", out object? sampling) &&
                sampling.ToString() == "Point" &&
                texture.CustomProperties.TryGetValue("MaxMipmap", out object? mip) &&
                mip.ToString() == "7" &&
                texture.Tags.Contains("move-test-tag") &&
                cached.RelativePath == texture.RelativePath &&
                width == 4 && height == 4 && pixels.Length == 16 &&
                metadataUpdated;
        }

        private static bool RenameAudioPreservesMetadata()
        {
            string oldPath = Path.Combine(movedDirectory, "Sounds", "beep.wav");
            string newPath = Path.Combine(movedDirectory, "Sounds", "renamed-beep.wav");

            AssetRenameResult result = AssetDatabase.RenameAsset(audioId, "renamed-beep.wav");
            AssetMetadata? audio = AssetDatabase.GetAssetMetadataByID(audioId);
            if (audio == null) return false;

            using JsonDocument metadata = ReadFolderMetadata(
                Path.Combine(movedDirectory, "Sounds", "Sounds.divmeta"));
            bool metadataUpdated =
                !TryGetAsset(metadata.RootElement, "beep.wav", out _) &&
                TryGetAsset(metadata.RootElement, "renamed-beep.wav", out JsonElement renamed) &&
                renamed.GetProperty("ID").GetString() == audioId;

            return result.Success &&
                !File.Exists(oldPath) && File.Exists(newPath) &&
                audio.ID == audioId && audio.Type == AssetType.Audio &&
                audio.FileName == "renamed-beep.wav" &&
                audio.RelativePath == AssetDatabase.GetProjectRelativePath(newPath) &&
                metadataUpdated;
        }

        private static bool RenameFolderPreservesAssets()
        {
            string renamedDirectory = Path.Combine(assetsDirectory, "RenamedMoved");
            string oldRelativeFolder = AssetDatabase.GetProjectRelativePath(movedDirectory);
            string newRelativeFolder = AssetDatabase.GetProjectRelativePath(renamedDirectory);

            AssetRenameResult result = AssetDatabase.RenameFolder(movedDirectory, "RenamedMoved");
            AssetMetadata? texture = AssetDatabase.GetAssetMetadataByID(textureId);
            AssetMetadata? audio = AssetDatabase.GetAssetMetadataByID(audioId);
            AssetMetadata? material = AssetDatabase.GetAssetMetadataByID(materialId);
            AssetMetadata? collision = AssetDatabase.GetAssetMetadataByID(movedCollisionId);
            TextureAsset? cached = ProjectManager.AssetManager?.Get<TextureAsset>(textureId);

            if (texture == null || audio == null || material == null || collision == null || cached == null)
                return false;

            string newMetadataPath = Path.Combine(renamedDirectory, "RenamedMoved.divmeta");
            string newSoundsMetadataPath = Path.Combine(renamedDirectory, "Sounds", "Sounds.divmeta");
            if (!File.Exists(newMetadataPath) || !File.Exists(newSoundsMetadataPath)) return false;
            if (File.Exists(Path.Combine(renamedDirectory, "Moved.divmeta"))) return false;

            using JsonDocument metadata = ReadFolderMetadata(newMetadataPath);
            using JsonDocument soundsMetadata = ReadFolderMetadata(newSoundsMetadataPath);

            bool folderKeysRemapped =
                !AssetDatabase.Folders.ContainsKey(oldRelativeFolder) &&
                AssetDatabase.Folders.ContainsKey(newRelativeFolder) &&
                AssetDatabase.Folders.ContainsKey(Path.Combine(newRelativeFolder, "Sounds"));

            bool pathsRemapped =
                texture.RelativePath == AssetDatabase.GetProjectRelativePath(
                    Path.Combine(renamedDirectory, "renamed-checker.png")) &&
                audio.RelativePath == AssetDatabase.GetProjectRelativePath(
                    Path.Combine(renamedDirectory, "Sounds", "renamed-beep.wav")) &&
                material.RelativePath == AssetDatabase.GetProjectRelativePath(
                    Path.Combine(renamedDirectory, "thing.mat")) &&
                collision.RelativePath == AssetDatabase.GetProjectRelativePath(
                    Path.Combine(renamedDirectory, "collision.png")) &&
                cached.RelativePath == texture.RelativePath;

            bool idsPreserved =
                texture.ID == textureId && audio.ID == audioId &&
                material.ID == materialId && collision.ID == movedCollisionId &&
                AssetDatabase.GetAllAssets().Count() == 5;

            bool metadataRemapped =
                metadata.RootElement.GetProperty("FolderPath").GetString() == newRelativeFolder &&
                TryGetAsset(metadata.RootElement, "renamed-checker.png", out JsonElement movedTexture) &&
                movedTexture.GetProperty("RelativePath").GetString() == texture.RelativePath &&
                soundsMetadata.RootElement.GetProperty("FolderPath").GetString() ==
                    AssetDatabase.GetProjectRelativePath(Path.Combine(renamedDirectory, "Sounds")) &&
                TryGetAsset(soundsMetadata.RootElement, "renamed-beep.wav", out JsonElement movedAudio) &&
                movedAudio.GetProperty("RelativePath").GetString() == audio.RelativePath;

            if (result.Success && folderKeysRemapped && pathsRemapped && idsPreserved && metadataRemapped)
            {
                movedDirectory = renamedDirectory;
                return true;
            }
            return false;
        }

        private static bool RenameScriptPreservesMetadata()
        {
            string scriptsDirectory = Path.Combine(assetsDirectory, "Scripts");
            Directory.CreateDirectory(scriptsDirectory);
            string sourcePath = Path.Combine(scriptsDirectory, "OldScript.cs");
            File.WriteAllText(sourcePath, "public class OldScript { }\n");

            AssetDatabase.RefreshFolderTree(scriptsDirectory);
            AssetMetadata? script = AssetDatabase.GetAllAssets().FirstOrDefault(
                asset => asset.RelativePath == AssetDatabase.GetProjectRelativePath(sourcePath));
            if (script == null) return false;

            string scriptId = script.ID;
            ScriptAsset? cached = ProjectManager.AssetManager?
                .LoadAssetAsync<ScriptAsset>(scriptId).GetAwaiter().GetResult();
            if (cached == null) return false;

            string renamedPath = Path.Combine(scriptsDirectory, "RenamedScript.cs");
            AssetRenameResult result = AssetDatabase.RenameAsset(scriptId, "RenamedScript.cs");
            AssetMetadata? renamed = AssetDatabase.GetAssetMetadataByID(scriptId);

            bool renamedCorrectly = result.Success &&
                renamed != null &&
                renamed.ID == scriptId &&
                renamed.Type == AssetType.Script &&
                renamed.FileName == "RenamedScript.cs" &&
                renamed.RelativePath == AssetDatabase.GetProjectRelativePath(renamedPath) &&
                !File.Exists(sourcePath) && File.Exists(renamedPath) &&
                cached.RelativePath == renamed.RelativePath &&
                cached.CompileTarget == ScriptCompileTarget.Player;

            // Remove the temporary script and its metadata so the remaining checks and
            // the final project count keep their original baseline.
            if (File.Exists(renamedPath)) File.Delete(renamedPath);
            AssetDatabase.RefreshFolderTree(scriptsDirectory);

            return renamedCorrectly &&
                AssetDatabase.GetAssetMetadataByID(scriptId) == null &&
                AssetDatabase.GetAllAssets().Count() == 5;
        }

        private static bool ProjectReopenKeepsMetadata()
        {
            ProjectManager.CloseProject();
            if (!ProjectManager.LoadProject(projectDirectory)) return false;
            AssetDatabase.StopFileWatcher();

            AssetMetadata? texture = AssetDatabase.GetAssetMetadataByID(textureId);
            AssetMetadata? audio = AssetDatabase.GetAssetMetadataByID(audioId);
            AssetMetadata? material = AssetDatabase.GetAssetMetadataByID(materialId);

            if (texture == null || audio == null || material == null) return false;

            string movedKey = AssetDatabase.GetProjectRelativePath(movedDirectory);
            string soundsKey = AssetDatabase.GetProjectRelativePath(
                Path.Combine(movedDirectory, "Sounds"));

            TextureAsset? loaded = ProjectManager.AssetManager?
                .LoadAssetAsync<TextureAsset>(textureId).GetAwaiter().GetResult();

            return texture.ID == textureId &&
                texture.RelativePath == AssetDatabase.GetProjectRelativePath(
                    Path.Combine(movedDirectory, "renamed-checker.png")) &&
                texture.CustomProperties.TryGetValue("Sampling", out object? sampling) &&
                sampling.ToString() == "Point" &&
                texture.CustomProperties.TryGetValue("MaxMipmap", out object? mip) &&
                mip.ToString() == "7" &&
                texture.Tags.Contains("move-test-tag") &&
                AssetDatabase.Folders[movedKey].Assets.ContainsKey("renamed-checker.png") &&
                audio.RelativePath == AssetDatabase.GetProjectRelativePath(
                    Path.Combine(movedDirectory, "Sounds", "renamed-beep.wav")) &&
                AssetDatabase.Folders[soundsKey].Assets.ContainsKey("renamed-beep.wav") &&
                material.RelativePath == AssetDatabase.GetProjectRelativePath(
                    Path.Combine(movedDirectory, "thing.mat")) &&
                loaded != null && loaded.RelativePath == texture.RelativePath &&
                AssetDatabase.GetAllAssets().Count() == 5;
        }

        private static JsonDocument ReadFolderMetadata(string path) =>
            JsonDocument.Parse(File.ReadAllText(path));

        private static bool TryGetAsset(JsonElement root, string fileName, out JsonElement asset)
        {
            asset = default;
            if (!root.TryGetProperty("Assets", out JsonElement assets)) return false;
            if (!assets.TryGetProperty(fileName, out asset)) return false;
            return true;
        }

        #endregion
    }
}
