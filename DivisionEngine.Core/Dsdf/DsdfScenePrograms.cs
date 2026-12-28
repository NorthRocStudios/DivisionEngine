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
using DivisionEngine.Settings;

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
            DsdfBounds? bounds, int instructionOffset, int chainOffset, int materialOffset,
            int flags, int leafCount, int leafBoundOffset, int leafBoundCount,
            int subBoundOffset, int subBoundCount,
            int unionLeafOffset, int unionLeafCount,
            int distanceInstructionOffset, int distanceInstructionCount,
            int spineOffset, int spineStageCount)
        {
            Asset = asset;
            Program = program;
            Bounds = bounds;
            InstructionOffset = instructionOffset;
            ChainOffset = chainOffset;
            MaterialOffset = materialOffset;
            Flags = flags;
            LeafCount = leafCount;
            LeafBoundOffset = leafBoundOffset;
            LeafBoundCount = leafBoundCount;
            SubBoundOffset = subBoundOffset;
            SubBoundCount = subBoundCount;
            UnionLeafOffset = unionLeafOffset;
            UnionLeafCount = unionLeafCount;
            DistanceInstructionOffset = distanceInstructionOffset;
            DistanceInstructionCount = distanceInstructionCount;
            SpineOffset = spineOffset;
            SpineStageCount = spineStageCount;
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

        /// <summary>
        /// Conservative program classification bits (see <see cref="DsdfCertification"/>),
        /// stored in <c>SDFObjectDTO.parameters.x</c> for the scene shader.
        /// </summary>
        public int Flags { get; }

        /// <summary>Number of leaf instructions in the program (leaf-mask bits).</summary>
        public int LeafCount { get; }

        /// <summary>First leaf bound lobe record in the shared leaf-bound table.</summary>
        public int LeafBoundOffset { get; }

        /// <summary>Number of leaf bound lobe records for this program.</summary>
        public int LeafBoundCount { get; }

        /// <summary>
        /// First conservative object-level sub-bound cell record in the shared table
        /// (0 when the program has no sub-bounds; this is not a leaf-mask offset).
        /// </summary>
        public int SubBoundOffset { get; }

        /// <summary>Number of object-level sub-bound cells; 0 when absent.</summary>
        public int SubBoundCount { get; }

        /// <summary>
        /// First leaf-only instruction of the compact certified-union evaluator in the
        /// shared union-leaf table (0 = not a certified union program).
        /// </summary>
        public int UnionLeafOffset { get; }

        /// <summary>Number of leaf-only instructions in the compact union program.</summary>
        public int UnionLeafCount { get; }

        /// <summary>
        /// First instruction of the material-free distance-only stream in the shared
        /// <see cref="DsdfSceneSnapshot.Instructions"/> table. The stream is the full
        /// postfix program with every set_material (0x0601) instruction removed.
        /// </summary>
        public int DistanceInstructionOffset { get; }

        /// <summary>Number of instructions in the distance-only stream.</summary>
        public int DistanceInstructionCount { get; }

        /// <summary>
        /// First record of the stage/operand table the smooth-union spine evaluator reads
        /// (<see cref="DsdfSpineBuilder"/>), in the shared union-node table.
        /// </summary>
        public int SpineOffset { get; }

        /// <summary>Number of spine stages; 0 when the program has no spine table.</summary>
        public int SpineStageCount { get; }
    }

    /// <summary>Immutable snapshot of the shared DSDF GPU tables.</summary>
    public sealed record DsdfSceneSnapshot(
        int Version,
        DsdfPreviewNode[] Instructions,
        DsdfPreviewChainOp[] Chains,
        DSDFMaterialDTO[] Materials,
        DsdfLeafBound[] LeafBounds,
        DsdfPreviewNode[] UnionLeafNodes,
        DsdfLeafBound[] SubBounds);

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
        private static readonly List<DsdfLeafBound> leafBounds = [];
        private static readonly List<DsdfLeafBound> subBounds = [];
        private static readonly List<DsdfPreviewNode> unionLeafNodes = [];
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
                leafBounds.Clear();
                subBounds.Clear();
                unionLeafNodes.Clear();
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
        /// Conservative object-level sub-bounds for uncertified DSDF programs. On by
        /// default via <see cref="EngineSettings.DsdfSubBounds"/> (exposed as the
        /// "DSDF Sub-Bounds Culling" checkbox in Settings). The environment variables
        /// <c>DIVISION_ENABLE_DSDF_SUBBOUNDS=1</c> / <c>DIVISION_DISABLE_DSDF_SUBBOUNDS=1</c>
        /// and dsdfbench's <c>--dsdf-subbounds on|off</c> override the setting for a run.
        /// Certified leaf bounds and leaf-mask capacity are unaffected.
        /// </summary>
        public static bool SubBoundsEnabled { get; private set; } = ReadSubBoundsDefault();

        private static bool ReadSubBoundsDefault()
        {
            string? enable = Environment.GetEnvironmentVariable("DIVISION_ENABLE_DSDF_SUBBOUNDS");
            if (enable is "1" or "true" or "TRUE") return true;
            string? disable = Environment.GetEnvironmentVariable("DIVISION_DISABLE_DSDF_SUBBOUNDS");
            if (disable is "1" or "true" or "TRUE") return false;
            return EngineSettings.Instance.DsdfSubBounds;
        }

        /// <summary>
        /// Enables or disables the sub-bounds path. When the value changes, cached programs
        /// and shared tables are dropped so the next frame rebuilds with or without the
        /// graph-derived sub-bounds (the Settings checkbox takes effect immediately; the
        /// bounds overlay follows the rebuilt DTOs).
        /// </summary>
        public static void SetSubBoundsEnabled(bool enabled)
        {
            lock (Gate)
            {
                if (SubBoundsEnabled == enabled) return;
                SubBoundsEnabled = enabled;
                Programs.Clear();
                instructions.Clear();
                chains.Clear();
                materials.Clear();
                leafBounds.Clear();
                subBounds.Clear();
                unionLeafNodes.Clear();
                failedLoads.Clear();
                warnedPrograms.Clear();
                version++;
            }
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
                return new DsdfSceneSnapshot(version, [.. instructions], [.. chains], [.. materials],
                    [.. leafBounds], [.. unionLeafNodes], [.. subBounds]);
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

            // Conservative exact-union certification plus its analytic leaf bounds. Only
            // certified programs get leaf bounds (and the derived bounds-verified bit);
            // everything else keeps the full interpreter and the old auxiliary culls.
            int flags = DsdfCertification.Classify(preview);
            // Conservative programs whose field magnitude is safe for the 5-probe self-AO
            // estimator get the separate (weaker) probe-safe bit; see IsSelfAoProbeSafe.
            if (flags == 0 && DsdfCertification.IsSelfAoProbeSafe(preview))
                flags |= DsdfCertification.SelfAoProbeFlag;

            // Uncertified programs can still get a conservative object-level sub-bounds
            // grid (never leaf bounds and never the exactness/verified-bounds bits). The
            // grid is consumed by the per-ray object candidate mask and the bounds overlay.
            // Enabled by the EngineSettings checkbox by default; unsupported ops keep the
            // old object path.
            DsdfLeafBound[] subBoundRecords = [];
            int subBoundCount = 0;
            if ((flags & DsdfCertification.ExactUnionFlag) == 0 && SubBoundsEnabled &&
                DsdfSubBoundsBuilder.TryBuild(preview, out subBoundRecords, out subBoundCount))
            {
                flags |= DsdfCertification.SubBoundsFlag;
            }
            DsdfLeafBound[] leafBoundRecords = [];
            int leafCount = 0;
            if ((flags & DsdfCertification.ExactUnionFlag) != 0)
            {
                if (DsdfLeafBoundsBuilder.TryBuild(preview, out leafBoundRecords, out leafCount))
                {
                    if (DsdfCertification.BoundsContainLeafUnion(document.Bounds, leafBoundRecords))
                        flags |= DsdfCertification.BoundsVerifiedFlag;
                }
                else
                {
                    // The builder and the classifier must agree; without bounds the
                    // program stays uncertified and the old paths remain in effect.
                    flags = 0;
                    leafCount = 0;
                    leafBoundRecords = [];
                }
            }

            // Certified union programs also get a compact leaf-only instruction list: a
            // hard union's distance is simply the minimum of its exact leaf distances, so
            // the stack machine, the union ops and all set_material bookkeeping can be
            // skipped for the distance-only path (see DsdfUnionField in the shader).
            DsdfPreviewNode[] unionLeaves = [];
            if ((flags & DsdfCertification.ExactUnionFlag) != 0)
            {
                List<DsdfPreviewNode> leaves = [];
                foreach (DsdfPreviewNode node in preview.Nodes)
                    if (DsdfCertification.IsExactLeaf(node.Op)) leaves.Add(node);
                unionLeaves = [.. leaves];
            }

            // Uncertified union/smooth-union roots get a stage/operand table so the shader can
            // fold the spine without the postfix stack machine (see DsdfSpineBuilder). The
            // residual operands index the distance stream relatively; the absolute base is
            // added below once it is known.
            DsdfPreviewNode[] spineNodes = [];
            int spineStageCount = 0;
            if ((flags & DsdfCertification.ExactUnionFlag) == 0 &&
                DsdfSpineBuilder.TryBuild(preview, out DsdfPreviewNode[] builtSpine, out spineStageCount))
            {
                spineNodes = builtSpine;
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
                int leafBoundOffset = leafBounds.Count;
                int subBoundOffset = subBounds.Count;
                int unionLeafOffset = unionLeafNodes.Count;
                instructions.AddRange(preview.Nodes);
                int distanceInstructionOffset = instructions.Count;
                instructions.AddRange(preview.DistanceNodes);
                chains.AddRange(preview.ChainOps);
                materials.AddRange(converted);
                leafBounds.AddRange(leafBoundRecords);
                subBounds.AddRange(subBoundRecords);
                unionLeafNodes.AddRange(unionLeaves);
                if (spineNodes.Length > 0)
                {
                    for (int i = 0; i < spineNodes.Length; i++)
                    {
                        if (spineNodes[i].Op < 0)
                        {
                            DsdfPreviewNode operand = spineNodes[i];
                            operand.ChainStart += distanceInstructionOffset;
                            spineNodes[i] = operand;
                        }
                    }
                }
                int spineOffset = unionLeafNodes.Count;
                unionLeafNodes.AddRange(spineNodes);
                version++;
                return new DsdfSceneProgram(asset, preview, document.Bounds,
                    instructionOffset, chainOffset, materialOffset, flags,
                    leafCount, leafBoundOffset, leafBoundRecords.Length,
                    subBoundOffset, subBoundRecords.Length,
                    unionLeafOffset, unionLeaves.Length,
                    distanceInstructionOffset, preview.DistanceNodes.Length,
                    spineOffset, spineStageCount);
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
