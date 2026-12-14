//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Projects;
using DivisionEngine.Projects.Assets;
using DivisionEngine.Rendering;

namespace DivisionEngine.Dsdf
{
    /// <summary>
    /// One DSDF asset flattened for the scene renderer. The offsets address the shared
    /// GPU instruction, transform-chain and material tables owned by
    /// <see cref="DsdfScenePrograms"/>.
    /// </summary>
    public sealed class DsdfSceneProgram
    {
        internal DsdfSceneProgram(DSDFAsset asset, DsdfPreviewProgram program,
            DsdfBounds? bounds, int instructionOffset, int chainOffset, int materialOffset)
        {
            Asset = asset;
            Program = program;
            Bounds = bounds;
            InstructionOffset = instructionOffset;
            ChainOffset = chainOffset;
            MaterialOffset = materialOffset;
        }

        /// <summary>Loaded asset this program was built from.</summary>
        public DSDFAsset Asset { get; }

        /// <summary>Flattened postfix program.</summary>
        public DsdfPreviewProgram Program { get; }

        /// <summary>Declared bounds, if the document has any.</summary>
        public DsdfBounds? Bounds { get; }

        /// <summary>First instruction in the shared instruction table.</summary>
        public int InstructionOffset { get; }

        /// <summary>First transform chain in the shared chain table.</summary>
        public int ChainOffset { get; }

        /// <summary>First material in the shared material table.</summary>
        public int MaterialOffset { get; }

        /// <summary>Number of instructions in the shared instruction table.</summary>
        public int InstructionCount => Program.Nodes.Length;

        /// <summary>Number of materials in the shared material table.</summary>
        public int MaterialCount => Program.Materials.Length;
    }

    /// <summary>Immutable snapshot of the shared DSDF GPU tables.</summary>
    public sealed record DsdfSceneSnapshot(
        int Version,
        DsdfPreviewNode[] Instructions,
        DsdfPreviewChainOp[] Chains,
        DSDFMaterialDTO[] Materials);

    /// <summary>
    /// Builds and caches flattened DSDF programs for scene instances. Programs are built
    /// once per loaded asset and appended to shared tables; SDFObjectDTO entries refer to
    /// them by offset, so several entities can instance the same model without copying
    /// the graph.
    /// </summary>
    public static class DsdfScenePrograms
    {
        /// <summary>Stack depth the scene shader's register stack supports.</summary>
        public const int MaxStackDepth = 16;

        private static readonly Lock Gate = new();
        private static readonly Dictionary<string, DsdfSceneProgram> Programs = [];
        private static readonly List<DsdfPreviewNode> instructions = [];
        private static readonly List<DsdfPreviewChainOp> chains = [];
        private static readonly List<DSDFMaterialDTO> materials = [];
        private static readonly HashSet<string> pendingLoads = [];
        private static readonly HashSet<string> failedLoads = [];
        private static readonly HashSet<string> warnedPrograms = [];
        private static int version;

        static DsdfScenePrograms()
        {
            // Asset IDs and programs belong to one project; drop the old tables when a
            // new project opens so a long editing session does not retain every model.
            ProjectManager.ProjectLoaded += Reset;
        }

        private static void Reset()
        {
            lock (Gate)
            {
                Programs.Clear();
                instructions.Clear();
                chains.Clear();
                materials.Clear();
                failedLoads.Clear();
                warnedPrograms.Clear();
                version++;
            }
        }

        /// <summary>Monotonic version of the shared tables.</summary>
        public static int Version
        {
            get { lock (Gate) return version; }
        }

        /// <summary>
        /// Returns the flattened program for an asset, loading the asset on a worker thread
        /// when it is not loaded yet. A null result means "not ready"; the renderer skips
        /// the instance until a later frame.
        /// </summary>
        /// <param name="assetId">DSDF asset GUID.</param>
        /// <param name="program">Flattened program when ready.</param>
        /// <returns>True when the program can be rendered.</returns>
        public static bool TryGet(string assetId, out DsdfSceneProgram? program)
        {
            program = null;
            if (string.IsNullOrEmpty(assetId)) return false;

            DSDFAsset? asset = ProjectManager.AssetManager?.Get<DSDFAsset>(assetId);
            if (asset == null || !asset.IsLoaded || asset.Document == null)
            {
                EnsureLoaded(assetId);
                return false;
            }

            lock (Gate)
            {
                if (Programs.TryGetValue(assetId, out DsdfSceneProgram? existing) &&
                    ReferenceEquals(existing.Asset, asset))
                {
                    program = existing;
                    return true;
                }
            }

            DsdfSceneProgram? built = Build(asset);
            if (built == null) return false;

            lock (Gate)
            {
                Programs[assetId] = built;
                program = built;
                return true;
            }
        }

        /// <summary>Copies the shared GPU tables into a snapshot.</summary>
        public static DsdfSceneSnapshot Snapshot()
        {
            lock (Gate)
            {
                return new DsdfSceneSnapshot(version, [.. instructions], [.. chains], [.. materials]);
            }
        }

        private static DsdfSceneProgram? Build(DSDFAsset asset)
        {
            DsdfDocument? source = asset.Document;
            if (source == null) return null;

            DsdfDocument document = DsdfControls.ApplyDefaults(source);
            if (!DsdfPreviewProgram.TryBuild(document, out DsdfPreviewProgram? preview, out string? reason) ||
                preview == null)
            {
                WarnOnce($"{asset.ID}:{reason}",
                    $"DSDF renderer: '{asset.Metadata.FileName}' cannot be drawn: {reason}");
                return null;
            }
            if (preview.MaxStackDepth > MaxStackDepth)
            {
                WarnOnce($"{asset.ID}:stack",
                    $"DSDF renderer: '{asset.Metadata.FileName}' needs stack depth " +
                    $"{preview.MaxStackDepth}, above the scene limit of {MaxStackDepth}.");
                return null;
            }
            if (preview.Nodes.Length == 0)
            {
                WarnOnce($"{asset.ID}:empty",
                    $"DSDF renderer: '{asset.Metadata.FileName}' produced an empty program.");
                return null;
            }

            DSDFMaterialDTO[] converted = new DSDFMaterialDTO[document.Materials.Count];
            for (int i = 0; i < converted.Length; i++)
            {
                DsdfMaterial material = document.Materials[i];
                converted[i] = new DSDFMaterialDTO
                {
                    BaseColor = material.BaseColor,
                    AbsorptionColor = material.AbsorptionColor,
                    Emission = material.Emission,
                    Metallic = material.Metallic,
                    Roughness = material.Roughness,
                    Specular = material.Specular,
                    Ior = material.Ior,
                    Transmission = material.Transmission,
                    AbsorptionDistance = material.AbsorptionDistance,
                    EmissionStrength = material.EmissionStrength,
                    Occlusion = material.Occlusion,
                    NormalStrength = material.NormalStrength,
                };
            }

            lock (Gate)
            {
                int instructionOffset = instructions.Count;
                int chainOffset = chains.Count;
                int materialOffset = materials.Count;
                instructions.AddRange(preview.Nodes);
                chains.AddRange(preview.ChainOps);
                materials.AddRange(converted);
                version++;
                return new DsdfSceneProgram(asset, preview, document.Bounds,
                    instructionOffset, chainOffset, materialOffset);
            }
        }

        private static void EnsureLoaded(string assetId)
        {
            lock (Gate)
            {
                if (pendingLoads.Contains(assetId) || failedLoads.Contains(assetId)) return;
                pendingLoads.Add(assetId);
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    AssetManager? manager = ProjectManager.AssetManager;
                    if (manager == null)
                    {
                        lock (Gate) failedLoads.Add(assetId);
                        return;
                    }
                    DSDFAsset? asset = await manager.LoadAssetAsync<DSDFAsset>(assetId).ConfigureAwait(false);
                    lock (Gate)
                    {
                        if (asset == null) failedLoads.Add(assetId);
                    }
                }
                catch (Exception ex)
                {
                    lock (Gate) failedLoads.Add(assetId);
                    Debug.Warning($"DSDF renderer: could not load asset '{assetId}': {ex.Message}");
                }
                finally
                {
                    lock (Gate) pendingLoads.Remove(assetId);
                }
            });
        }

        private static void WarnOnce(string key, string message)
        {
            lock (Gate)
            {
                if (!warnedPrograms.Add(key)) return;
            }
            Debug.Warning(message);
        }
    }
}
