//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Dsdf;
using DivisionEngine.Editor.ViewModels;
using DivisionEngine.Nodes;
using DivisionEngine.Nodes.Geometry;
using DivisionEngine.Nodes.Math;
using DivisionEngine.Nodes.Sdf;
using DivisionEngine.Nodes.Values;
using DivisionEngine.Rendering;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using static DivisionEngine.Editor.CliChecks;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// Headless regression checks for the DSDF format integration and the Geometry Editor
    /// node library: operator table coverage, JSON/binary readers, validation, the
    /// hash-consed evaluator, node-graph import/export and conformance vectors. Run with
    /// <c>DivisionEngine.Editor.exe --cli geometrytest</c>.
    /// </summary>
    internal static class GeometryTest
    {
        private static string assetDirectory = string.Empty;

        private const int ExpectedConformanceAssets = 6;
        private const int ExpectedConformanceSamplesPerAsset = 12;
        private const int ExpectedConformanceSamples =
            ExpectedConformanceAssets * ExpectedConformanceSamplesPerAsset;

        // Published conformance.json still encodes the prototype hex-prism formula, which
        // subtracts the prism radius a second time (reference/dsdf.py:714-716). The engine
        // uses the corrected bounded formula pinned by DemoLibraryTest.HexPrismIsBounded.
        // The three synthetic samples contain hex prisms, so these vectors are expected to
        // differ until OPS/reference/conformance.json are reconciled upstream. Keep the
        // override table explicit: every entry is checked against the published value and
        // the current engine value, and stale or unexpected mismatches fail this test.
        private const string HexPrismDeviation =
            "hex-prism correction (OPS/reference still use the doubled-radius formula)";

        private static readonly Dictionary<(string Asset, int Sample), (double Published, double Engine, string Reason)>
            KnownConformanceDeviations = new()
            {
                [("synthetic_1991.dsdf", 5)] = (-0.071281, -0.067883788, HexPrismDeviation),
                [("synthetic_1991.dsdf", 6)] = (-0.129152, -0.129004054, HexPrismDeviation),
                [("synthetic_1991.dsdf", 8)] = (0.171444, 0.171535706, HexPrismDeviation),
                [("synthetic_1991.dsdf", 9)] = (0.434862, 0.438957306, HexPrismDeviation),
                [("synthetic_1991.dsdf", 10)] = (0.823836, 0.862183132, HexPrismDeviation),
                [("synthetic_233.dsdf", 1)] = (0.091704, 0.228821558, HexPrismDeviation),
                [("synthetic_233.dsdf", 3)] = (0.289269, 0.340948985, HexPrismDeviation),
                [("synthetic_233.dsdf", 4)] = (0.023359, 0.050648315, HexPrismDeviation),
                [("synthetic_233.dsdf", 5)] = (-0.00815, -0.007537471, HexPrismDeviation),
                [("synthetic_233.dsdf", 7)] = (0.803048, 0.886501578, HexPrismDeviation),
                [("synthetic_233.dsdf", 8)] = (0.323233, 0.323660710, HexPrismDeviation),
                [("synthetic_233.dsdf", 9)] = (0.465539, 0.511519832, HexPrismDeviation),
                [("synthetic_233.dsdf", 10)] = (0.861853, 0.991630922, HexPrismDeviation),
                [("synthetic_794.dsdf", 0)] = (0.054051, 0.069284616, HexPrismDeviation),
                [("synthetic_794.dsdf", 1)] = (0.085674, 0.117961574, HexPrismDeviation),
                [("synthetic_794.dsdf", 4)] = (-0.071696, -0.067369016, HexPrismDeviation),
                [("synthetic_794.dsdf", 5)] = (-0.042078, -0.040856379, HexPrismDeviation),
                [("synthetic_794.dsdf", 9)] = (0.445068, 0.454252298, HexPrismDeviation),
                [("synthetic_794.dsdf", 10)] = (0.823836, 0.942143228, HexPrismDeviation),
            };

        /// <summary>Runs the geometry/DSDF checks.</summary>
        /// <param name="args">CLI arguments (unused).</param>
        /// <returns>True when the command was handled.</returns>
        public static bool Run(string[] args)
        {
            CliArgs.Validate(args, Array.Empty<string>());
            CliChecks.Reset();
            assetDirectory = Path.Combine(AppContext.BaseDirectory, "CLI", "TestAssets");
            Console.WriteLine("divisioncli geometrytest: DSDF format + Geometry Editor checks");
            Console.WriteLine($"  assets: {assetDirectory}");

            Check("operator table describes every v0.1 opcode", OperatorTableCoversFormat);
            Check("every operator has a registered editor node", EveryOperatorHasNode);
            Check("JSON document round-trips through reader/writer", JsonRoundTrips);
            Check("JSON reader rejects malformed documents", JsonRejectsInvalid);
            Check("binary reader reads the prototype sample container", BinaryReaderReadsFrog);
            Check("binary reader rejects unknown header flags", BinaryRejectsUnknownFlags);
            Check("validator enforces depth, arity and budget limits", ValidatorEnforcesLimits);
            Check("unknown opcodes degrade to a union", UnknownOpcodeDegrades);
            Check("hash-consed evaluator bounds a diamond DAG", EvaluatorHashConses);
            Check("evaluator matches published conformance vectors", EvaluatorMatchesConformance);
            Check("hard intersect uses the winning operand material", HardIntersectMaterialFollowsWinner);
            Check("DSDF document imports into a node graph", DocumentImportsIntoGraph);
            Check("imported graph evaluates to the same field", ImportedGraphEvaluates);
            Check("graph exports back to a conforming .dsdf", GraphExportsConformingDocument);
            Check("materials and controls survive graph round trips", MaterialsAndControlsRoundTrip);
            Check("spec material fields round-trip", SpecMaterialFieldsRoundTrip);
            Check("emission strength scales and zero disables preview emission", EmissionStrengthAffectsPreview);
            Check("numeric upstream nodes are baked into constants", NumericNodesAreBaked);
            Check("node closure formulas agree with the document evaluator", ClosureAgreesWithEvaluator);
            Check("link matches the published sdLink formula", LinkMatchesPublishedFormula);
            Check("onion and slice match their modifier formulas", OnionAndSliceMatchFormulas);
            Check("onion and slice round-trip through the geometry graph", NewNodesRoundTripThroughGraph);
            Check("link, onion and slice preview through the GPU path", NewOperatorPreviews);
            Check("preview renderer draws the frog and the starter graph", PreviewRendererRenders);
            Check("compute shader renders the DSDF preview", ComputePreviewRenders);
            Check("preview BRDF responds to metallic, roughness and emission", PreviewBrdfResponds);
            Check("cancelled preview renders never surface exceptions", PreviewCancellationIsSilent);
            Check("Split Vector 3 node is registered and loadable", SplitVector3NodeIsRegistered);
            Check("node catalogs separate geometry from shared base nodes", NodeCatalogsAreScoped);
            Check("merged Boolean nodes preserve imported operations", MergedBooleanRoundTrip);
            Check("geometry export coerces polymorphic math values", MathToGeometryParameterCoercion);
            Check("[Color] marks float4 properties as colours", ColorAttributeMarksColors);
            Check("Geometry Editor document actions round-trip a .dsdf", EditorDocumentActionsRoundTrip);

            Console.WriteLine();
            Console.WriteLine($"geometrytest: {CliChecks.Passed} passed, {CliChecks.Failed} failed");
            DivisionCLI.SetExitCode(CliChecks.Failed == 0 ? 0 : 1);
            return true;
        }

        private static GeometryPreviewCamera PreviewCamera(float yaw, float pitch, float distance, float3? target = null)
            => new() { Target = target ?? default, Yaw = yaw, Pitch = pitch, Distance = distance };


        private static (bool, string?) OperatorTableCoversFormat()
        {
            if (DsdfOperators.All.Count < 37)
                return (false, $"only {DsdfOperators.All.Count} operators are described");
            HashSet<uint> seen = [];
            foreach (DsdfOperatorInfo info in DsdfOperators.All)
            {
                if (!seen.Add(info.Opcode)) return (false, $"duplicate opcode 0x{info.Opcode:X4}");
                if (info.ParameterCount > DsdfLimits.MaxParamsPerNode)
                    return (false, $"{info.Name} declares too many parameters");
                if (info.MinInputs > info.MaxInputs)
                    return (false, $"{info.Name} has an inverted input range");
                if (string.IsNullOrWhiteSpace(info.MenuPath) || string.IsNullOrWhiteSpace(info.Title))
                    return (false, $"{info.Name} has no editor metadata");
            }
            return (DsdfOperators.TryGet(DsdfOpcode.Sphere, out _) &&
                    DsdfOperators.TryGet(DsdfOpcode.SetMaterial, out _),
                "sphere or set_material missing");
        }

        private static (bool, string?) EveryOperatorHasNode()
        {
            NodeTypeRegistry.EnsureAssembly(typeof(Node).Assembly);
            IReadOnlyList<uint> missing = DsdfNodeCatalog.MissingOperators;
            if (missing.Count > 0)
                return (false, "no editor node for " + string.Join(", ", missing.Select(op => $"0x{op:X4}")));

            foreach (uint opcode in DsdfNodeCatalog.Opcodes)
            {
                if (!DsdfNodeCatalog.TryGetType(opcode, out Type? type) || type is null)
                    return (false, $"catalog lost type for 0x{opcode:X4}");
                if (NodeTypeRegistry.GetRegistration(type) is null)
                    return (false, $"{type.Name} is not registered as a node type");
            }
            return (true, null);
        }

        private static (bool, string?) JsonRoundTrips()
        {
            DsdfDocument original = BuildAllOperatorsDocument();
            string json = DsdfWriter.WriteJson(original);
            DsdfReadResult read = DsdfReader.Read(System.Text.Encoding.UTF8.GetBytes(json));
            DsdfDocument restored = read.Document;
            if (restored.Nodes.Count != original.Nodes.Count)
                return (false, $"node count {restored.Nodes.Count} != {original.Nodes.Count}");
            if (restored.Root != original.Root) return (false, "root changed");
            if (restored.Controls.Count != original.Controls.Count) return (false, "controls changed");
            if (restored.Materials.Count != original.Materials.Count) return (false, "materials changed");
            for (int i = 0; i < original.Nodes.Count; i++)
            {
                if (restored.Nodes[i].Opcode != original.Nodes[i].Opcode)
                    return (false, $"node {i} opcode changed");
                if (!restored.Nodes[i].Inputs.SequenceEqual(original.Nodes[i].Inputs))
                    return (false, $"node {i} inputs changed");
                if (!restored.Nodes[i].Parameters.SequenceEqual(original.Nodes[i].Parameters))
                    return (false, $"node {i} parameters changed");
            }
            return (true, null);
        }

        private static (bool, string?) JsonRejectsInvalid()
        {
            const string header = """
                {
                  "format": "dsdf", "version": "0.1", "units": "m", "up": "+Y",
                  "graph": { "root": %ROOT%, "nodes": [ %NODES% ] }
                }
                """;
            (string, bool)[] cases =
            [
                (header.Replace("%ROOT%", "0").Replace("%NODES%", "[1,[1],[0]]"), true),   // self reference
                (header.Replace("%ROOT%", "0").Replace("%NODES%", "[1,[],[]]"), true),     // missing parameter
                (header.Replace("%ROOT%", "5").Replace("%NODES%", "[1,[1],[]]"), true),   // bad root
                (header.Replace("%ROOT%", "0").Replace("%NODES%", "[65535,[],[]]"), true), // unknown no inputs
                (header.Replace("%ROOT%", "0").Replace("%NODES%", "[1,[\"nan\"],[]]"), true), // type
                (header.Replace("%ROOT%", "0").Replace("%NODES%", "[1,[1],[]]").Replace("\"units\": \"m\"", "\"units\": \"cm\""), true),
                (header.Replace("%ROOT%", "0").Replace("%NODES%", "[1,[1],[]]").Replace("\"version\": \"0.1\"", "\"version\": \"9.0\""), true),
                (header.Replace("%ROOT%", "0").Replace("%NODES%", "[1,[1],[]]"), false),  // valid control
            ];

            foreach ((string json, bool shouldThrow) in cases)
            {
                bool threw = false;
                try
                {
                    DsdfReader.ReadJson(json);
                }
                catch (DsdfFormatException)
                {
                    threw = true;
                }
                if (threw != shouldThrow)
                    return (false, (shouldThrow ? "accepted invalid JSON: " : "rejected valid JSON: ") + json);
            }
            return (true, null);
        }

        private static (bool, string?) BinaryReaderReadsFrog()
        {
            string path = Path.Combine(assetDirectory, "frog.dsdf");
            if (!File.Exists(path)) return (false, $"missing test asset {path}");
            DsdfReadResult read = DsdfReader.ReadFile(path);
            if (read.Form != DsdfPayloadForm.Binary) return (false, "sample was not detected as the binary container");
            if (read.Document.Nodes.Count != 146) return (false, $"node count {read.Document.Nodes.Count}");
            if (read.Document.Root != 145) return (false, $"root {read.Document.Root}");
            if (read.Document.Materials.Count != 4) return (false, $"materials {read.Document.Materials.Count}");
            if (read.Document.Controls.Count != 1) return (false, $"controls {read.Document.Controls.Count}");
            if (read.Document.Metadata.Name != "Demo Frog") return (false, $"name {read.Document.Metadata.Name}");
            // Re-encode as JSON and read again; both forms share one model.
            DsdfDocument again = DsdfReader.ReadJson(DsdfWriter.WriteJson(read.Document)).Document;
            return (again.Nodes.Count == 146, "JSON form of the binary asset did not validate");
        }

        private static (bool, string?) BinaryRejectsUnknownFlags()
        {
            string path = Path.Combine(assetDirectory, "frog.dsdf");
            byte[] bytes = File.ReadAllBytes(path);
            bytes[8] = 0x80; // an undefined header flag
            try
            {
                DsdfReader.Read(bytes);
                return (false, "unknown header flags were accepted");
            }
            catch (DsdfFormatException)
            {
                return (true, null);
            }
        }

        private static (bool, string?) ValidatorEnforcesLimits()
        {
            static DsdfDocument Valid()
            {
                DsdfDocument doc = new();
                doc.Emit(DsdfOpcode.Sphere, [1f]);
                doc.Root = 0;
                return doc;
            }

            DsdfDocument deep = new();
            int root = deep.Emit(DsdfOpcode.Sphere, [1f]);
            for (int i = 0; i < 5000; i++) root = deep.Emit(DsdfOpcode.Translate, [0f, 0f, 0f], [root]);
            deep.Root = root;
            if (DsdfValidator.Check(deep).IsValid) return (false, "5000-deep chain was accepted");

            DsdfDocument wide = Valid();
            wide.Nodes.Add(new DsdfNode(DsdfOpcode.UnionList, [], [.. Enumerable.Repeat(0, 5000)]));
            wide.Root = 1;
            if (DsdfValidator.Check(wide).IsValid) return (false, "5000-input union_list was accepted");

            DsdfDocument tinyPeriod = new();
            int a = tinyPeriod.Emit(DsdfOpcode.Sphere, [1f]);
            tinyPeriod.Root = tinyPeriod.Emit(DsdfOpcode.RepeatCartesian, [1e-9f, 1e-9f, 1e-9f], [a]);
            if (DsdfValidator.Check(tinyPeriod).IsValid) return (false, "1e-9 repeat period was accepted");

            DsdfDocument radial = new();
            int b = radial.Emit(DsdfOpcode.Sphere, [1f]);
            radial.Root = radial.Emit(DsdfOpcode.RepeatRadial, [1e9f, 1f, 1f], [b]);
            if (DsdfValidator.Check(radial).IsValid) return (false, "1e9 radial count was accepted");

            DsdfDocument budget = new();
            int sphere = budget.Emit(DsdfOpcode.Sphere, [1f]);
            for (int i = 0; i < 6000; i++)
                budget.Nodes.Add(new DsdfNode(DsdfOpcode.UnionList, [], [.. Enumerable.Repeat(sphere, 100)]));
            budget.Root = budget.Nodes.Count - 1;
            if (DsdfValidator.Check(budget).IsValid) return (false, "600000 total inputs were accepted");

            DsdfDocument nonFinite = new();
            nonFinite.Nodes.Add(new DsdfNode(DsdfOpcode.Sphere, [float.NaN], []));
            nonFinite.Root = 0;
            if (DsdfValidator.Check(nonFinite).IsValid) return (false, "NaN parameter was accepted");

            if (!DsdfValidator.Check(Valid()).IsValid) return (false, "a trivial valid document failed validation");
            return (true, null);
        }

        private static (bool, string?) UnknownOpcodeDegrades()
        {
            DsdfDocument doc = new();
            int sphere = doc.Emit(DsdfOpcode.Sphere, [1f]);
            doc.Nodes.Add(new DsdfNode(0xF0AA, [], [sphere]));
            doc.Root = 1;
            DsdfValidationResult check = DsdfValidator.Check(doc);
            if (!check.IsValid) return (false, "unknown opcode with inputs should be legal");

            DsdfEvaluator evaluator = new(doc);
            float distance = evaluator.Evaluate(new float3(2f, 0f, 0f));
            if (MathF.Abs(distance - 1f) > 1e-4f)
                return (false, $"degraded union evaluated {distance}, expected 1");

            string json = DsdfWriter.WriteJson(doc);
            DsdfReadResult read = DsdfReader.ReadJson(json);
            if (read.Warnings.Count == 0) return (false, "reader did not warn about the unknown opcode");
            return (true, null);
        }

        private static (bool, string?) EvaluatorHashConses()
        {
            DsdfDocument doc = new();
            int node = doc.Emit(DsdfOpcode.Sphere, [1f]);
            for (int i = 0; i < 18; i++) node = doc.Emit(DsdfOpcode.Union, [], [node, node]);
            doc.Root = node;

            DsdfEvaluator evaluator = new(doc);
            if (evaluator.DistinctNodeCount > 25)
                return (false, $"hash-consing kept {evaluator.DistinctNodeCount} distinct nodes");

            Stopwatch timer = Stopwatch.StartNew();
            for (int i = 0; i < 1000; i++)
                evaluator.Evaluate(new float3(1.5f, 0.25f, -0.5f));
            timer.Stop();
            return (timer.ElapsedMilliseconds < 1000,
                $"1000 samples took {timer.ElapsedMilliseconds} ms (exponential DAG?)");
        }

        private static (bool, string?) EvaluatorMatchesConformance()
        {
            using JsonDocument conformance = JsonDocument.Parse(
                File.ReadAllText(Path.Combine(assetDirectory, "conformance.json")));
            JsonProperty[] sections = conformance.RootElement.EnumerateObject().ToArray();
            if (sections.Length != ExpectedConformanceAssets)
                return (false, $"conformance.json contains {sections.Length} assets, expected " +
                               $"{ExpectedConformanceAssets}");

            List<string> failures = [];
            int checkedAssets = 0;
            int checkedSamples = 0;
            int knownDeviations = 0;
            foreach (JsonProperty section in sections)
            {
                string asset = section.Name;
                string path = Path.Combine(assetDirectory, asset);
                if (!File.Exists(path))
                {
                    failures.Add($"missing test asset {asset}");
                    continue;
                }

                JsonElement expected = section.Value;
                if (!expected.TryGetProperty("samples", out JsonElement samples) ||
                    samples.ValueKind != JsonValueKind.Array)
                {
                    failures.Add($"{asset}: conformance entry has no samples array");
                    continue;
                }

                int sampleCount = samples.GetArrayLength();
                if (sampleCount != ExpectedConformanceSamplesPerAsset)
                    failures.Add($"{asset}: expected {ExpectedConformanceSamplesPerAsset} conformance " +
                                 $"vectors, found {sampleCount}");

                DsdfDocument document = DsdfReader.ReadFile(path).Document;
                DsdfEvaluator evaluator = new(document);
                double worstAssetError = 0;
                int worstIndex = -1;
                int assetSamples = 0;
                int assetDeviations = 0;
                foreach (JsonElement sample in samples.EnumerateArray())
                {
                    JsonElement point = sample[0];
                    float3 p = new(point[0].GetSingle(), point[1].GetSingle(), point[2].GetSingle());
                    float actual = evaluator.Evaluate(p);
                    double target = sample[1].GetDouble();
                    double error = Math.Abs(actual - target);
                    if (error > worstAssetError)
                    {
                        worstAssetError = error;
                        worstIndex = assetSamples;
                    }

                    double tolerance = 1e-6 + 1e-5 * Math.Abs(target);
                    bool isKnown = KnownConformanceDeviations.TryGetValue((asset, assetSamples), out var known);
                    if (error <= tolerance)
                    {
                        if (isKnown)
                            failures.Add($"{asset} sample {assetSamples}: recorded {known.Reason} " +
                                         "deviation now matches the published value; remove the stale override");
                    }
                    else if (!isKnown)
                    {
                        failures.Add(
                            $"{asset} sample {assetSamples} at ({p.x},{p.y},{p.z}): " +
                            $"expected {target:0.######}, got {actual:0.######}, " +
                            $"error {error:0.######E+00} exceeds {tolerance:0.######E+00}");
                    }
                    else
                    {
                        bool publishedStale = Math.Abs(target - known.Published) >
                                              1e-6 + 1e-5 * Math.Abs(known.Published);
                        bool engineChanged = Math.Abs(actual - known.Engine) >
                                             2e-4 + 1e-5 * Math.Abs(known.Engine);
                        if (publishedStale)
                            failures.Add($"{asset} sample {assetSamples}: known-deviation override is stale " +
                                         $"(published {target:0.######} != recorded {known.Published:0.######}); " +
                                         "update or remove the override");
                        else if (engineChanged)
                            failures.Add($"{asset} sample {assetSamples}: engine value {actual:0.######} differs " +
                                         $"from the recorded known-deviation value {known.Engine:0.######} " +
                                         $"(published {target:0.######}); investigate before accepting");
                        else
                        {
                            knownDeviations++;
                            assetDeviations++;
                            Console.WriteLine($"      known deviation {asset} sample {assetSamples}: " +
                                              $"published {target:0.######}, engine {actual:0.000000} ({known.Reason})");
                        }
                    }

                    checkedSamples++;
                    assetSamples++;
                }

                Console.WriteLine($"    {asset,-28} worst {worstAssetError:0.####E+00} " +
                                  $"(sample {worstIndex}, {assetSamples} points, {assetDeviations} known)");
                checkedAssets++;
            }

            if (failures.Count > 0)
            {
                int shown = Math.Min(6, failures.Count);
                string detail = string.Join(" | ", failures.Take(shown));
                if (failures.Count > shown) detail += $" (+{failures.Count - shown} more)";
                return (false, detail);
            }

            if (checkedAssets != ExpectedConformanceAssets || checkedSamples != ExpectedConformanceSamples)
                return (false, $"conformance coverage was {checkedAssets} assets / {checkedSamples} vectors; " +
                               $"expected {ExpectedConformanceAssets} / {ExpectedConformanceSamples}");

            if (knownDeviations != KnownConformanceDeviations.Count)
                return (false, $"accepted {knownDeviations} known deviation(s) but " +
                               $"{KnownConformanceDeviations.Count} are recorded; update the override table");

            Console.WriteLine($"    conformance coverage: {checkedAssets} assets, {checkedSamples} vectors, " +
                              $"{knownDeviations} documented hex-prism deviation(s)");
            return (true, null);
        }

        private static (bool, string?) DocumentImportsIntoGraph()
        {
            DsdfDocument document = DsdfReader.ReadFile(Path.Combine(assetDirectory, "frog.dsdf")).Document;
            DsdfImportResult imported = DsdfGraphConverter.Import(document);
            NodeGraph graph = imported.Graph;
            int geometryNodes = graph.Nodes.Count(node => node is IDsdfGeometryNode);
            if (geometryNodes != document.Nodes.Count)
                return (false, $"imported {geometryNodes} geometry nodes, expected {document.Nodes.Count}");
            if (graph.Nodes.OfType<GeometryOutputNode>().Count() != 1)
                return (false, "no geometry output node was created");
            int controlNodes = graph.Nodes.OfType<GeometryParameterNode>().Count();
            List<Node> importedNodes = [.. graph.Nodes.Take(document.Nodes.Count)];
            bool hasRepresentableControl = document.Controls.Any(control => control.Targets.Any(target =>
            {
                if (target.NodeIndex < 0 || target.NodeIndex >= importedNodes.Count) return false;
                return importedNodes[target.NodeIndex] is IDsdfGeometryNode geometry &&
                       geometry.GetParameterPort(target.ParamIndex) is not null;
            }));
            if (controlNodes > document.Controls.Count)
                return (false, $"created {controlNodes} control nodes for {document.Controls.Count} controls");
            if (controlNodes == 0 && hasRepresentableControl)
                return (false, "control nodes were not recreated");
            foreach (Node node in graph.Nodes)
            {
                if (node.X < -1000 || node.Y < -1000 || node.X > 50000)
                    return (false, $"layout left {node.Name} at an invalid position");
            }
            return (true, null);
        }

        private static (bool, string?) ImportedGraphEvaluates()
        {
            DsdfDocument document = DsdfReader.ReadFile(Path.Combine(assetDirectory, "frog.dsdf")).Document;
            NodeGraph graph = DsdfGraphConverter.Import(document).Graph;
            GeometryOutputNode output = graph.Nodes.OfType<GeometryOutputNode>().First();
            if (!graph.TryEvaluateNode(output, out object? value, out string? error))
                return (false, error);
            if (value is not SdfShape shape) return (false, $"output evaluated to {value?.GetType().Name ?? "null"}");

            using JsonDocument conformance = JsonDocument.Parse(
                File.ReadAllText(Path.Combine(assetDirectory, "conformance.json")));
            double worst = 0;
            foreach (JsonElement sample in conformance.RootElement.GetProperty("frog.dsdf")
                         .GetProperty("samples").EnumerateArray())
            {
                JsonElement p = sample[0];
                float expected = sample[1].GetSingle();
                float actual = shape.Evaluate(new float3(p[0].GetSingle(), p[1].GetSingle(), p[2].GetSingle()));
                double sampleError = Math.Abs(actual - expected);
                worst = Math.Max(worst, sampleError);
                if (sampleError > 1e-4)
                    return (false, $"closure graph sample error {sampleError:0.#######} (worst {worst:0.#######})");
            }
            return (true, null);
        }

        private static (bool, string?) GraphExportsConformingDocument()
        {
            string path = Path.Combine(assetDirectory, "frog.dsdf");
            DsdfDocument original = DsdfReader.ReadFile(path).Document;
            DsdfImportResult imported = DsdfGraphConverter.Import(original);
            DsdfExportResult exported = DsdfGraphConverter.Export(imported.Graph, "Demo Frog",
                original.Materials, original.Bounds);
            DsdfDocument document = exported.Document;
            if (document.Nodes.Count != original.Nodes.Count)
                return (false, $"exported {document.Nodes.Count} nodes, expected {original.Nodes.Count}");
            if (document.Root < 0 || document.Root >= document.Nodes.Count) return (false, "bad exported root");

            Dictionary<uint, int> expectedOps = original.Nodes
                .GroupBy(node => node.Opcode).ToDictionary(group => group.Key, group => group.Count());
            Dictionary<uint, int> actualOps = document.Nodes
                .GroupBy(node => node.Opcode).ToDictionary(group => group.Key, group => group.Count());
            if (expectedOps.Count != actualOps.Count ||
                expectedOps.Any(pair => !actualOps.TryGetValue(pair.Key, out int count) || count != pair.Value))
                return (false, "exported opcode histogram differs from the source");

            string json = DsdfWriter.WriteJson(document);
            string outputDirectory = ArtifactDirectory();
            Directory.CreateDirectory(outputDirectory);
            string outPath = Path.Combine(outputDirectory, "frog.roundtrip.dsdf");
            File.WriteAllText(outPath, json);
            DsdfDocument reread = DsdfReader.ReadJson(json).Document;

            DsdfEvaluator sourceEvaluator = new(original);
            DsdfEvaluator exportedEvaluator = new(reread);
            for (int i = 0; i < 12; i++)
            {
                float x = (i % 4) * 0.75f - 1f;
                float y = ((i / 4) % 3) * 0.5f;
                float z = (i % 3) * 0.6f - 0.6f;
                float3 p = new(x, y, z);
                float expected = sourceEvaluator.Evaluate(p);
                float actual = exportedEvaluator.Evaluate(p);
                if (MathF.Abs(expected - actual) > 1e-5f + MathF.Abs(expected) * 1e-3f)
                    return (false, $"round-trip mismatch at ({x},{y},{z}): {expected} vs {actual}");
            }
            return (true, null);
        }

        private static (bool, string?) MaterialsAndControlsRoundTrip()
        {
            // Frog: document materials must survive graph import/export. Its control drives
            // one component of a vector parameter, which the editor models as a constant;
            // the round trip must report that instead of silently dropping the material
            // table or inventing a wrong control.
            DsdfDocument original = DsdfReader.ReadFile(Path.Combine(assetDirectory, "frog.dsdf")).Document;
            DsdfImportResult imported = DsdfGraphConverter.Import(original);
            DsdfExportResult exported = DsdfGraphConverter.Export(imported.Graph, "Demo Frog",
                original.Materials, original.Bounds);
            if (exported.Document.Materials.Count != original.Materials.Count)
                return (false, $"materials {exported.Document.Materials.Count} != {original.Materials.Count}");
            DsdfMaterial skin = exported.Document.Materials[0];
            DsdfMaterial originalSkin = original.Materials[0];
            if (MathF.Abs(skin.BaseColor.y - originalSkin.BaseColor.y) > 1e-6f)
                return (false, "material base colour changed");

            // A scalar control is fully representable: export must write one control with
            // one target, and importing the result must recreate the control node.
            NodeGraph graph = SampleGraph();
            GeometryParameterNode control = new() { Name = "head_width", DefaultValue = 0.8f, Minimum = 0.2f, Maximum = 2f };
            graph.AddNode(control);
            DsdfSphereNode sphere = graph.Nodes.OfType<DsdfSphereNode>().First();
            Connect(graph, control.Outputs[0], sphere.FindPort("Radius", NodePortDirection.Input), "control -> radius");
            DsdfExportResult controlled = DsdfGraphConverter.Export(graph, "Control Test");
            if (controlled.Document.Controls.Count != 1)
                return (false, $"expected 1 exported control, got {controlled.Document.Controls.Count}");
            DsdfControl exportedControl = controlled.Document.Controls[0];
            if (exportedControl.Targets.Count != 1) return (false, "exported control has no target");
            if (MathF.Abs(exportedControl.DefaultValue - 0.8f) > 1e-6f)
                return (false, "control default was not exported");
            DsdfImportResult reimported = DsdfGraphConverter.Import(controlled.Document);
            if (reimported.Graph.Nodes.OfType<GeometryParameterNode>().Count() != 1)
                return (false, "control node was lost on re-import");
            return (true, null);
        }

        private static (bool, string?) SpecMaterialFieldsRoundTrip()
        {
            DsdfDocument document = new();
            document.Materials.Add(new DsdfMaterial
            {
                Name = "glass",
                BaseColor = new float4(0.2f, 0.4f, 0.6f, 0.8f),
                Metallic = 0.1f,
                Roughness = 0.2f,
                Specular = 0.7f,
                Ior = 1.7f,
                Transmission = 0.85f,
                AbsorptionColor = new float4(0.9f, 0.8f, 0.7f, 0.6f),
                AbsorptionDistance = 2.5f,
                Emission = new float4(0.1f, 0.2f, 0.3f, 1f),
                EmissionStrength = 2f,
                NormalStrength = 0.75f,
                Occlusion = 0.4f,
            });
            document.Nodes.Add(new DsdfNode(DsdfOpcode.Sphere, [1f], []));
            document.Root = 0;

            string json = DsdfWriter.WriteJson(document);
            DsdfReadResult read = DsdfReader.Read(System.Text.Encoding.UTF8.GetBytes(json));
            DsdfMaterial restored = read.Document.Materials[0];
            bool same = restored.Specular == 0.7f && restored.Ior == 1.7f &&
                        restored.Transmission == 0.85f &&
                        restored.AbsorptionColor.x == 0.9f &&
                        restored.AbsorptionColor.y == 0.8f &&
                        restored.AbsorptionColor.z == 0.7f &&
                        restored.AbsorptionColor.w == 0.6f &&
                        restored.AbsorptionDistance == 2.5f &&
                        restored.EmissionStrength == 2f &&
                        restored.NormalStrength == 0.75f && restored.Occlusion == 0.4f &&
                        restored.Emission.x == 0.1f && restored.Emission.y == 0.2f &&
                        restored.Emission.z == 0.3f;
            return (same, "a spec material field changed through the codec");
        }

        private static (bool, string?) NumericNodesAreBaked()
        {
            NodeGraph graph = SampleGraph();
            DsdfExportResult export = DsdfGraphConverter.Export(graph, "Bake Test");
            DsdfDocument document = export.Document;
            if (export.BakedNodeCount < 2)
                return (false, $"expected at least 2 baked numeric nodes, got {export.BakedNodeCount}");
            // The sphere is the first node: radius should be the evaluated radius constant.
            DsdfNode sphere = document.Nodes[0];
            if (sphere.Opcode != DsdfOpcode.Sphere) return (false, "unexpected first node");
            if (MathF.Abs(sphere.Parameters[0] - 1.25f) > 1e-5f)
                return (false, $"baked radius {sphere.Parameters[0]} != 1.25");
            return (true, null);
        }

        private static (bool, string?) ClosureAgreesWithEvaluator()
        {
            // Evaluate a representative graph built in the editor, then export it and
            // evaluate the document: the two paths must agree on the surface.
            NodeGraph graph = SampleGraph();
            GeometryOutputNode output = graph.Nodes.OfType<GeometryOutputNode>().First();
            if (!graph.TryEvaluateNode(output, out object? value, out string? error)) return (false, error);
            if (value is not SdfShape shape) return (false, "graph output was not an SdfShape");
            DsdfEvaluator evaluator = new(DsdfGraphConverter.Export(graph, "Parity").Document);

            double worst = 0;
            for (int i = 0; i < 40; i++)
            {
                float x = (i % 5) * 0.45f - 0.9f;
                float y = ((i / 5) % 4) * 0.4f;
                float z = (i / 20) * 0.8f - 0.4f;
                float3 p = new(x, y, z);
                float closure = shape.Evaluate(p);
                float document = evaluator.Evaluate(p);
                double parityError = Math.Abs(closure - document);
                worst = Math.Max(worst, parityError);
                if (parityError > 2e-4)
                    return (false,
                        $"closure and document differ by {parityError:0.######} at ({x:0.##},{y:0.##},{z:0.##})");
            }
            return (true, null);
        }

        private static (bool, string?) LinkMatchesPublishedFormula()
        {
            // iq, "Distance, Gradients, and Derivatives for 3D Signed Distance Functions":
            // q = (p.x, p.y - clamp(p.y, -le, le), p.z); w = length(q.xy);
            // sdLink = length(vec2(w - r1, q.z)) - r2.
            const float le = 0.6f;
            const float r1 = 0.3f;
            const float r2 = 0.1f;
            DsdfDocument document = new();
            document.Root = document.Emit(DsdfOpcode.Link, [le, r1, r2]);
            DsdfEvaluator evaluator = new(document);
            if (!evaluator.TryCreateFastShape(out SdfShape? shape) || shape is null)
                return (false, "the link did not compile to a fast shape");

            static float Reference(float3 p, float le, float r1, float r2)
            {
                float qy = p.y - Math.Clamp(p.y, -le, le);
                float w = MathF.Sqrt(p.x * p.x + qy * qy);
                return MathF.Sqrt((w - r1) * (w - r1) + p.z * p.z) - r2;
            }

            double worst = 0;
            for (int i = 0; i < 11; i++)
            {
                for (int j = 0; j < 11; j++)
                {
                    for (int k = 0; k < 7; k++)
                    {
                        float3 p = new((i - 5) * 0.17f, (j - 5) * 0.17f, (k - 3) * 0.11f);
                        float expected = Reference(p, le, r1, r2);
                        float actual = evaluator.Evaluate(p);
                        float closure = shape.Evaluate(p);
                        double error = Math.Abs(actual - expected);
                        worst = Math.Max(worst, error);
                        if (error > 1e-4)
                            return (false,
                                $"document link differs from sdLink by {error:0.#######} " +
                                $"at ({p.x:0.##},{p.y:0.##},{p.z:0.##})");
                        if (MathF.Abs(closure - expected) > 1e-4f)
                            return (false,
                                $"link closure differs from sdLink at ({p.x:0.##},{p.y:0.##},{p.z:0.##})");
                    }
                }
            }
            Console.WriteLine($"    link: worst error vs sdLink {worst:0.#######} over 847 samples");

            // Regression for the broken formula, which ignored Z and extruded a 2D
            // capsule forever: a point in front of the ring must be far outside it.
            float front = evaluator.Evaluate(new float3(0f, 0f, 2f));
            if (front < 1.5f)
                return (false, $"link still looks like an infinite extrusion (distance {front:0.###})");
            // The ring is hollow: its centre lies outside the tube, not on the surface.
            if (evaluator.Evaluate(new float3(0f, 0f, 0f)) <= 0f)
                return (false, "the link centre is inside the tube; the ring has no hole");
            return (true, null);
        }

        private static (bool, string?) OnionAndSliceMatchFormulas()
        {
            // Onion: a unit sphere with a 0.1 m wall every 0.25 m from the surface,
            // limited to two shells on each side.
            const float thickness = 0.1f;
            const float spacing = 0.25f;
            DsdfDocument onionDocument = new();
            int sphere = onionDocument.Emit(DsdfOpcode.Sphere, [1f]);
            onionDocument.Root = onionDocument.Emit(DsdfOpcode.Onion, [thickness, spacing, 2f], [sphere]);
            DsdfEvaluator onionEvaluator = new(onionDocument);
            if (!onionEvaluator.TryCreateFastShape(out SdfShape? onionShape) || onionShape is null)
                return (false, "onion did not compile to a fast shape");

            // The first shell straddles the surface, so 0.04 m outside is inside the wall.
            if (MathF.Abs(onionEvaluator.Evaluate(new float3(1.04f, 0f, 0f)) + 0.01f) > 1e-3f)
                return (false, "onion first shell does not sit on the sphere surface");
            // The second shell sits exactly one spacing inside the surface.
            if (MathF.Abs(onionEvaluator.Evaluate(new float3(0.75f, 0f, 0f)) + 0.05f) > 1e-3f)
                return (false, "onion second shell is not one spacing inside the surface");
            if (MathF.Abs(onionShape.Evaluate(new float3(0.75f, 0f, 0f)) + 0.05f) > 1e-3f)
                return (false, "onion closure and document evaluator disagree");
            // The gap halfway between the two shells is empty.
            if (onionEvaluator.Evaluate(new float3(0.875f, 0f, 0f)) <= 0f)
                return (false, "onion filled the gap between shells");
            // Count=2 stops after two shells, so the core is hollow.
            if (onionEvaluator.Evaluate(new float3(0f, 0f, 0f)) <= 0.1f)
                return (false, "onion count did not empty the core");

            // Slice: the unit sphere cut by the plane y = 0.2, keeping y <= 0.2.
            DsdfDocument sliceDocument = new();
            int slicedSphere = sliceDocument.Emit(DsdfOpcode.Sphere, [1f]);
            sliceDocument.Root = sliceDocument.Emit(DsdfOpcode.Slice, [0f, 1f, 0f, 0.2f], [slicedSphere]);
            DsdfEvaluator sliceEvaluator = new(sliceDocument);
            if (!sliceEvaluator.TryCreateFastShape(out SdfShape? sliceShape) || sliceShape is null)
                return (false, "slice did not compile to a fast shape");

            double worst = 0;
            for (int i = 0; i < 9; i++)
            {
                for (int j = 0; j < 9; j++)
                {
                    for (int k = 0; k < 5; k++)
                    {
                        float x = (i - 4) * 0.31f;
                        float y = (j - 4) * 0.27f;
                        float z = (k - 2) * 0.29f;
                        float3 p = new(x, y, z);
                        float expected = MathF.Max(MathF.Sqrt(x * x + y * y + z * z) - 1f, y - 0.2f);
                        float actual = sliceEvaluator.Evaluate(p);
                        float closure = sliceShape.Evaluate(p);
                        double error = Math.Abs(actual - expected);
                        worst = Math.Max(worst, error);
                        if (error > 1e-4)
                            return (false,
                                $"slice differs from max(sphere, plane) by {error:0.#######} " +
                                $"at ({x:0.##},{y:0.##},{z:0.##})");
                        if (MathF.Abs(closure - expected) > 1e-4f)
                            return (false, $"slice closure differs at ({x:0.##},{y:0.##},{z:0.##})");
                    }
                }
            }
            Console.WriteLine($"    slice: worst error vs max(sphere, plane) {worst:0.#######} over 405 samples");

            // Above the plane is removed; below it the sphere is untouched.
            if (sliceEvaluator.Evaluate(new float3(0f, 0.5f, 0f)) <= 0f)
                return (false, "slice kept the half-space it should have removed");
            if (sliceEvaluator.Evaluate(new float3(0f, -0.5f, 0f)) >= 0f)
                return (false, "slice removed the half-space it should have kept");
            // The cut face itself is a surface.
            if (MathF.Abs(sliceEvaluator.Evaluate(new float3(0f, 0.2f, 0f))) > 1e-4f)
                return (false, "slice cut face is not on the surface");

            // An arbitrary normal must rotate the kept half-space with it.
            DsdfDocument diagonal = new();
            int diagonalSphere = diagonal.Emit(DsdfOpcode.Sphere, [1f]);
            diagonal.Root = diagonal.Emit(DsdfOpcode.Slice, [1f, 1f, 0f, 0f], [diagonalSphere]);
            float diagonalExpected = 0.5f * MathF.Sqrt(2f);
            if (MathF.Abs(new DsdfEvaluator(diagonal).Evaluate(new float3(0.5f, 0.5f, 0f)) -
                          diagonalExpected) > 1e-4f)
                return (false, "slice does not normalise an arbitrary plane normal");

            // A degenerate normal is a no-op rather than a division by zero.
            DsdfDocument degenerate = new();
            int degenerateSphere = degenerate.Emit(DsdfOpcode.Sphere, [1f]);
            degenerate.Root = degenerate.Emit(DsdfOpcode.Slice, [0f, 0f, 0f, 0f], [degenerateSphere]);
            if (MathF.Abs(new DsdfEvaluator(degenerate).Evaluate(new float3(2f, 0f, 0f)) - 1f) > 1e-4f)
                return (false, "slice with a zero normal altered the field");
            return (true, null);
        }

        private static (bool, string?) NewNodesRoundTripThroughGraph()
        {
            NodeGraph graph = new("Onion slice");
            DsdfSphereNode sphere = new() { Name = "Sphere", X = 10, Y = 10 };
            DsdfOnionNode onion = new() { Name = "Onion", X = 300, Y = 10 };
            onion.ApplyParameters([0.06f, 0.22f, 2f]);
            DsdfSliceNode slice = new() { Name = "Slice", X = 590, Y = 10 };
            slice.ApplyParameters([0f, 1f, 0f, 0f]);
            GeometryOutputNode output = new() { Name = "Geometry Output", X = 880, Y = 10 };
            graph.AddNode(sphere);
            graph.AddNode(onion);
            graph.AddNode(slice);
            graph.AddNode(output);
            Connect(graph, sphere.Outputs[0], onion.FindPort("Child", NodePortDirection.Input), "sphere -> onion");
            Connect(graph, onion.Outputs[0], slice.FindPort("Child", NodePortDirection.Input), "onion -> slice");
            Connect(graph, slice.Outputs[0], output.FindPort("SDF", NodePortDirection.Input), "slice -> output");

            if (!graph.TryEvaluateNode(output, out object? value, out string? error))
                return (false, error);
            if (value is not SdfShape shape) return (false, "the onion/slice graph produced no shape");

            DsdfExportResult export = DsdfGraphConverter.Export(graph, "Onion Slice");
            if (export.Document.Nodes.Count != 3)
                return (false, $"exported {export.Document.Nodes.Count} nodes instead of 3");
            if (!export.Document.Nodes.Any(node => node.Opcode == DsdfOpcode.Onion))
                return (false, "the onion node was not exported");
            if (!export.Document.Nodes.Any(node => node.Opcode == DsdfOpcode.Slice))
                return (false, "the slice node was not exported");

            DsdfImportResult imported = DsdfGraphConverter.Import(export.Document);
            if (imported.Graph.Nodes.OfType<DsdfOnionNode>().Count() != 1)
                return (false, "the onion node did not import back");
            if (imported.Graph.Nodes.OfType<DsdfSliceNode>().Count() != 1)
                return (false, "the slice node did not import back");

            // The native editor graph format must round-trip the new node types too.
            NodeGraph restored = NodeGraphSerializer.Deserialize(NodeGraphSerializer.Serialize(graph));
            if (restored.Nodes.OfType<DsdfOnionNode>().Count() != 1 ||
                restored.Nodes.OfType<DsdfSliceNode>().Count() != 1)
                return (false, "the onion/slice nodes did not survive native graph serialization");

            // The graph closure and the exported document must describe the same field.
            DsdfEvaluator evaluator = new(export.Document);
            for (int i = 0; i < 30; i++)
            {
                float3 p = new((i % 5) * 0.37f - 0.74f, ((i / 5) % 3) * 0.41f - 0.41f,
                    (i / 15) * 0.33f - 0.33f);
                float closure = shape.Evaluate(p);
                float document = evaluator.Evaluate(p);
                if (MathF.Abs(closure - document) > 2e-4f)
                    return (false, $"onion/slice closure and document differ at ({p.x:0.##},{p.y:0.##},{p.z:0.##})");
            }

            // The written form must survive a JSON round trip with both new opcodes.
            DsdfDocument reread = DsdfReader.ReadJson(DsdfWriter.WriteJson(export.Document)).Document;
            if (reread.Nodes.Count != export.Document.Nodes.Count)
                return (false, "the onion/slice document lost nodes in the JSON round trip");
            for (int i = 0; i < reread.Nodes.Count; i++)
            {
                if (reread.Nodes[i].Opcode != export.Document.Nodes[i].Opcode ||
                    !reread.Nodes[i].Parameters.SequenceEqual(export.Document.Nodes[i].Parameters))
                    return (false, $"node {i} changed in the onion/slice JSON round trip");
            }
            return (true, null);
        }

        private static (bool, string?) NewOperatorPreviews()
        {
            bool ready = DsdfComputePreview.WarmUpAsync().GetAwaiter().GetResult();
            if (!ready)
                return (false, "GPU preview unavailable: " + (DsdfComputePreview.Error ?? "unknown error"));

            string outputDirectory = ArtifactDirectory();
            Directory.CreateDirectory(outputDirectory);

            (bool Ok, string? Error) RenderPreview(string name, DsdfDocument document,
                GeometryPreviewCamera camera, int opcode)
            {
                if (!DsdfPreviewProgram.TryBuild(document, out DsdfPreviewProgram? program, out string? reason) ||
                    program is null)
                    return (false, $"{name}: could not flatten the GPU program: {reason}");
                if (!program.Nodes.Any(node => node.Op == opcode))
                    return (false, $"{name}: opcode 0x{opcode:X4} is missing from the GPU program");
                if (!DsdfComputePreview.TryRender(program, camera, 420, 320, out byte[]? pixels,
                        out string? failure) || pixels is null)
                    return (false, $"{name}: GPU render failed: {failure}");
                string path = Path.Combine(outputDirectory, name + ".png");
                if (!SaveBgraPng(pixels, 420, 320, path, out _))
                    return (false, $"{name}: could not write {path}");
                // Count surface pixels only; the sky gradient is dark but not black.
                int surfacePixels = 0;
                for (int i = 0; i < pixels.Length; i += 4)
                {
                    if ((pixels[i] + pixels[i + 1] + pixels[i + 2]) / 3 > 80) surfacePixels++;
                }
                if (surfacePixels < 420 * 320 / 100)
                    return (false, $"{name}: only {surfacePixels} surface pixels");
                Console.WriteLine($"    {name} preview: {program.Nodes.Length} instruction(s), " +
                                  $"{surfacePixels} surface pixels");
                return (true, null);
            }

            DsdfDocument link = new();
            link.Root = link.Emit(DsdfOpcode.Link, [0.6f, 0.3f, 0.1f]);
            (bool ok, string? error) = RenderPreview("link", link, PreviewCamera(0.7f, 0.45f, 2.6f), (int)DsdfOpcode.Link);
            if (!ok) return (false, error);

            // Onion alone, then onion + slice so the nested shells show in cross section.
            DsdfDocument onion = new();
            int onionSphere = onion.Emit(DsdfOpcode.Sphere, [1f]);
            onion.Root = onion.Emit(DsdfOpcode.Onion, [0.06f, 0.22f, 2f], [onionSphere]);
            (ok, error) = RenderPreview("onion", onion, PreviewCamera(0.7f, 0.4f, 4.2f), (int)DsdfOpcode.Onion);
            if (!ok) return (false, error);

            DsdfDocument cutOpen = new();
            int cutSphere = cutOpen.Emit(DsdfOpcode.Sphere, [1f]);
            int cutOnion = cutOpen.Emit(DsdfOpcode.Onion, [0.06f, 0.22f, 2f], [cutSphere]);
            cutOpen.Root = cutOpen.Emit(DsdfOpcode.Slice, [0f, 1f, 0f, 0f], [cutOnion]);
            (ok, error) = RenderPreview("onion-slice", cutOpen, PreviewCamera(0.7f, 0.5f, 4.2f), (int)DsdfOpcode.Slice);
            if (!ok) return (false, error);

            DsdfDocument slice = new();
            int sliceSphere = slice.Emit(DsdfOpcode.Sphere, [1f]);
            slice.Root = slice.Emit(DsdfOpcode.Slice, [0f, 1f, 0f, 0.15f], [sliceSphere]);
            (ok, error) = RenderPreview("slice", slice, PreviewCamera(0.7f, 0.5f, 4.0f), (int)DsdfOpcode.Slice);
            if (!ok) return (false, error);

            // A slice below a translate must carry that transform as its local-space
            // chain, or the GPU would cut along the wrong plane.
            DsdfDocument nested = new();
            int nestedSphere = nested.Emit(DsdfOpcode.Sphere, [1f]);
            int nestedSlice = nested.Emit(DsdfOpcode.Slice, [0f, 1f, 0f, 0f], [nestedSphere]);
            nested.Root = nested.Emit(DsdfOpcode.Translate, [1f, 0f, 0f], [nestedSlice]);
            if (!DsdfPreviewProgram.TryBuild(nested, out DsdfPreviewProgram? nestedProgram,
                    out string? nestedReason) || nestedProgram is null)
                return (false, "translated slice GPU program: " + nestedReason);
            int sliceInstruction = Array.FindIndex(nestedProgram.Nodes,
                node => node.Op == (int)DsdfOpcode.Slice);
            if (sliceInstruction < 0)
                return (false, "translated slice is missing from the GPU program");
            DsdfPreviewNode sliceNode = nestedProgram.Nodes[sliceInstruction];
            if (sliceNode.ChainCount != 1 || sliceNode.ChainStart < 0 ||
                nestedProgram.ChainOps[sliceNode.ChainStart].Op != (int)DsdfOpcode.Translate)
                return (false, "a slice under a transform is missing its local-space chain");
            float nestedExpected = MathF.Max(MathF.Sqrt(0.25f + 0.09f) - 1f, -0.3f);
            if (MathF.Abs(new DsdfEvaluator(nested).Evaluate(new float3(1.5f, -0.3f, 0f)) -
                          nestedExpected) > 1e-4f)
                return (false, "the translated slice cuts in the wrong space");
            return (true, null);
        }

        private static NodeGraph SampleGraph()
        {
            NodeGraph graph = new("Sample");
            FloatNode radius = new() { Value = 1.25f, X = 10, Y = 10 };
            FloatNode smoothing = new() { Value = 0.2f, X = 10, Y = 120 };
            Vector3Node offset = new() { X = 10, Y = 240 };
            offset.FindPort("X", NodePortDirection.Input)!.DefaultValue = 0.4f;
            DsdfSphereNode sphere = new() { X = 300, Y = 10 };
            DsdfRoundedBoxNode box = new() { X = 300, Y = 150 };
            box.ApplyParameters([0.6f, 0.6f, 0.6f, 0.05f]);
            DsdfSmoothUnionNode union = new() { X = 590, Y = 80 };
            DsdfTranslateNode translate = new() { X = 860, Y = 80 };
            GeometryOutputNode output = new() { X = 1140, Y = 80 };

            graph.AddNode(radius);
            graph.AddNode(smoothing);
            graph.AddNode(offset);
            graph.AddNode(sphere);
            graph.AddNode(box);
            graph.AddNode(union);
            graph.AddNode(translate);
            graph.AddNode(output);

            Connect(graph, radius.Outputs[0], sphere.FindPort("Radius", NodePortDirection.Input), "radius -> sphere");
            Connect(graph, sphere.Outputs[0], union.FindPort("A", NodePortDirection.Input), "sphere -> union A");
            Connect(graph, box.Outputs[0], union.FindPort("B", NodePortDirection.Input), "box -> union B");
            Connect(graph, smoothing.Outputs[0], union.FindPort("Smoothing", NodePortDirection.Input), "smoothing");
            Connect(graph, union.Outputs[0], translate.FindPort("Child", NodePortDirection.Input), "union -> translate");
            Connect(graph, offset.Outputs[0], translate.FindPort("Offset", NodePortDirection.Input), "offset");
            Connect(graph, translate.Outputs[0], output.FindPort("SDF", NodePortDirection.Input), "translate -> output");
            return graph;
        }

        private static void Connect(NodeGraph graph, NodePort output, NodePort? input, string label)
        {
            if (input is null) throw new InvalidOperationException($"{label}: input port missing");
            if (!graph.TryConnect(output, input, out _, out string? error))
                throw new InvalidOperationException($"{label}: {error}");
        }

        private static (bool, string?) PreviewRendererRenders()
        {
            string outputDirectory = ArtifactDirectory();
            Directory.CreateDirectory(outputDirectory);

            DsdfDocument frog = DsdfReader.ReadFile(Path.Combine(assetDirectory, "frog.dsdf")).Document;
            DsdfEvaluator frogEvaluator = new(frog);
            bool hasFastShape = frogEvaluator.TryCreateFastShape(out SdfShape? frogFastShape);
            GeometryPreviewCamera frogCamera = PreviewCamera(0.55f, 0.28f, 4.2f, new float3(0f, 0.5f, 0.05f));
            Stopwatch previewTimer = Stopwatch.StartNew();
            byte[] frogPixels = GeometryPreviewRenderer.RenderDocument(frog, frogEvaluator, frogCamera,
                420, 320, default, frogFastShape);
            previewTimer.Stop();
            Console.WriteLine($"    preview render: 420x320 frog took {previewTimer.ElapsedMilliseconds} ms " +
                              $"({frogEvaluator.DistinctNodeCount} distinct nodes, fast path={hasFastShape})");
            if (!SaveBgraPng(frogPixels, 420, 320, Path.Combine(outputDirectory, "frog.png"),
                    out int litFrogPixels))
                return (false, "could not write the frog preview PNG");
            if (litFrogPixels < 420 * 320 / 6)
                return (false, $"frog preview has only {litFrogPixels} lit pixels");

            // The starter graph the Geometry Editor opens with must also export and render.
            NodeGraph starter = BuildStarterGraphForTest();
            DsdfExportResult export = DsdfGraphConverter.Export(starter, "Starter");
            if (export.Warnings.Count > 0)
                Console.WriteLine("    starter export warnings: " + string.Join(" | ", export.Warnings));
            if (export.Document.Controls.Count != 1)
                return (false, $"starter graph exported {export.Document.Controls.Count} controls");
            DsdfEvaluator starterEvaluator = new(export.Document);
            GeometryPreviewCamera starterCamera = PreviewCamera(0.65f, 0.34f, 3.6f, new float3(0f, 0.22f, 0f));
            byte[] starterPixels = GeometryPreviewRenderer.RenderDocument(export.Document, starterEvaluator,
                starterCamera, 420, 320);
            if (!SaveBgraPng(starterPixels, 420, 320, Path.Combine(outputDirectory, "starter-graph.png"),
                    out int litStarterPixels))
                return (false, "could not write the starter graph PNG");
            if (litStarterPixels < 420 * 320 / 20)
                return (false, $"starter graph preview has only {litStarterPixels} lit pixels");
            return (true, null);
        }

        private static NodeGraph BuildStarterGraphForTest()
        {
            // Keep the headless starter graph in sync with the Geometry Editor's sample
            // content: a controlled rounded box with a material.
            NodeGraph graph = new("Starter");
            GeometryParameterNode control = new() { Name = "Corner Radius", DefaultValue = 0.08f };
            DsdfRoundedBoxNode box = new() { Name = "Rounded Box" };
            box.ApplyParameters([0.5f, 0.5f, 0.5f, 0.08f]);
            DsdfSetMaterialNode material = new()
            {
                Name = "Set Material",
                BaseColor = new float4(0.24f, 0.62f, 0.58f, 1f)
            };
            GeometryOutputNode output = new() { Name = "Geometry Output" };

            graph.AddNode(control);
            graph.AddNode(box);
            graph.AddNode(material);
            graph.AddNode(output);
            Connect(graph, control.Outputs[0], box.FindPort("Rounding", NodePortDirection.Input), "control");
            Connect(graph, box.Outputs[0], material.FindPort("SDF", NodePortDirection.Input), "box -> material");
            Connect(graph, material.Outputs[0], output.FindPort("SDF", NodePortDirection.Input), "material -> output");
            return graph;
        }

        private static (bool, string?) PreviewCancellationIsSilent()
        {
            // Regression for the smooth-union crash: orbiting or dragging a value
            // supersedes the in-flight preview render. Cancellation must be cooperative
            // and must never escape as an OperationCanceledException from Parallel.For,
            // which surfaced as an unhandled debugger exception while editing.
            DsdfDocument frog = DsdfReader.ReadFile(Path.Combine(assetDirectory, "frog.dsdf")).Document;
            DsdfEvaluator evaluator = new(frog);
            GeometryPreviewCamera camera = PreviewCamera(0.55f, 0.28f, 4.2f, new float3(0f, 0.5f, 0.05f));

            List<Task> renders = [];
            for (int i = 0; i < 12; i++)
            {
                CancellationTokenSource cancellation = new();
                renders.Add(Task.Run(() => GeometryPreviewRenderer.RenderDocument(
                    frog, evaluator, camera, 320, 240, cancellation.Token)));
                cancellation.Cancel();
            }

            bool completed;
            try
            {
                completed = Task.WaitAll([.. renders], TimeSpan.FromSeconds(15));
            }
            catch (AggregateException ex)
            {
                return (false, "a cancelled preview render threw: " + ex.Flatten().InnerExceptions[0].Message);
            }

            if (!completed)
            {
                int running = renders.Count(task => !task.IsCompleted);
                string states = string.Join(", ", renders.Select(task => task.Status));
                return (false, $"preview renders did not finish within 15 s " +
                               $"({running} of {renders.Count} still running; states: {states})");
            }

            Task? faulted = renders.FirstOrDefault(task => task.IsFaulted);
            return (faulted is null, faulted?.Exception?.GetBaseException().Message);
        }

        private static (bool, string?) HardIntersectMaterialFollowsWinner()
        {
            // SPEC section 5.4: an intersection inherits the material of the operand that
            // wins the max. Two overlapping unit spheres with different materials: at
            // x = -0.7 the right-hand sphere (material 1) is farther out and must win; at
            // x = +0.7 the left-hand sphere (material 0) wins; at the centre the tie keeps A.
            DsdfDocument document = new();
            document.Materials.Add(new DsdfMaterial { Name = "A", BaseColor = new float4(1f, 0f, 0f, 1f) });
            document.Materials.Add(new DsdfMaterial { Name = "B", BaseColor = new float4(0f, 0f, 1f, 1f) });
            int aSphere = document.Emit(DsdfOpcode.Sphere, [1f]);
            int aTranslate = document.Emit(DsdfOpcode.Translate, [-0.4f, 0f, 0f], [aSphere]);
            int a = document.Emit(DsdfOpcode.SetMaterial, [0f], [aTranslate]);
            int bSphere = document.Emit(DsdfOpcode.Sphere, [1f]);
            int bTranslate = document.Emit(DsdfOpcode.Translate, [0.4f, 0f, 0f], [bSphere]);
            int b = document.Emit(DsdfOpcode.SetMaterial, [1f], [bTranslate]);
            document.Root = document.Emit(DsdfOpcode.Intersect, [], [a, b]);

            DsdfEvaluator evaluator = new(document);
            if (!evaluator.TryCreateFastShape(out SdfShape? shape) || shape is null)
                return (false, "the intersection did not compile to a fast shape");

            foreach ((float3 point, int expectedMaterial, float expectedDistance) in new[]
                     {
                         (new float3(-0.7f, 0f, 0f), 1, 0.1f),
                         (new float3(0.7f, 0f, 0f), 0, 0.1f),
                         (new float3(0f, 0f, 0f), 0, -0.6f),
                     })
            {
                DsdfSample cpu = evaluator.EvaluateSample(point);
                SdfShapeSample closure = shape.Sample(point);
                if (cpu.Material != expectedMaterial)
                    return (false, $"CPU evaluator material at ({point.x},{point.y},{point.z}) was " +
                                   $"{cpu.Material}, expected {expectedMaterial}");
                if (closure.Material != expectedMaterial)
                    return (false, $"shape closure material at ({point.x},{point.y},{point.z}) was " +
                                   $"{closure.Material}, expected {expectedMaterial}");
                if (MathF.Abs(cpu.Distance - expectedDistance) > 1e-4f)
                    return (false, $"CPU distance at ({point.x},{point.y},{point.z}) was " +
                                   $"{cpu.Distance}, expected {expectedDistance}");
                if (MathF.Abs(closure.Distance - expectedDistance) > 1e-4f)
                    return (false, $"closure distance at ({point.x},{point.y},{point.z}) was " +
                                   $"{closure.Distance}, expected {expectedDistance}");
            }
            return (true, null);
        }

        private static (bool, string?) EmissionStrengthAffectsPreview()
        {
            // Preview emission is emission * emission_strength: strength 0 disables it and a
            // larger strength brightens it. Exercise the CPU preview renderer so this check
            // needs no GPU; the GPU preview uses the same material fields.
            static byte[] Render(float emissionStrength, float emission)
            {
                DsdfDocument document = new();
                int sphere = document.Emit(DsdfOpcode.Sphere, [1f]);
                document.Materials.Add(new DsdfMaterial
                {
                    Name = "emissive",
                    BaseColor = new float4(0.2f, 0.4f, 0.6f, 1f),
                    Metallic = 0f,
                    Roughness = 0.8f,
                    Emission = new float4(emission, emission * 0.5f, emission * 0.2f, 1f),
                    EmissionStrength = emissionStrength,
                });
                document.Root = document.Emit(DsdfOpcode.SetMaterial, [0f], [sphere]);
                DsdfEvaluator evaluator = new(document);
                evaluator.TryCreateFastShape(out SdfShape? fastShape);
                return GeometryPreviewRenderer.RenderDocument(document, evaluator,
                    PreviewCamera(0.55f, 0.28f, 3.2f), 96, 72, default, fastShape);
            }

            static long Brightness(byte[] pixels)
            {
                long total = 0;
                for (int i = 0; i + 3 < pixels.Length; i += 4) total += pixels[i] + pixels[i + 1] + pixels[i + 2];
                return total;
            }

            byte[] disabled = Render(0f, 2f);
            byte[] black = Render(1f, 0f);
            byte[] unit = Render(1f, 2f);
            byte[] strong = Render(6f, 2f);
            if (!disabled.AsSpan().SequenceEqual(black))
                return (false, "emission_strength 0 did not disable emission");
            if (Brightness(unit) <= Brightness(black))
                return (false, "emission did not brighten the surface at strength 1");
            if (Brightness(strong) <= Brightness(unit))
                return (false, "emission_strength 6 was not brighter than strength 1");
            return (true, null);
        }

        private static (bool, string?) SplitVector3NodeIsRegistered()
        {
            NodeTypeRegistry.EnsureAssembly(typeof(Node).Assembly);
            NodeTypeRegistration? registration = NodeTypeRegistry.GetRegistration(typeof(SplitVector3Node));
            if (registration is null)
                return (false, "SplitVector3Node has no node-menu registration");
            if (registration.Hidden)
                return (false, "SplitVector3Node is registered as hidden");
            if (!NodeTypeRegistry.TryCreate(registration.TypeId, out Node? node, out string? error) ||
                node is not SplitVector3Node split)
                return (false, error ?? "registered type did not create a SplitVector3Node");
            if (split.Inputs.Count != 1 || split.Outputs.Count != 3)
                return (false, $"SplitVector3Node has {split.Inputs.Count} input(s) and " +
                               $"{split.Outputs.Count} output(s), expected 1 and 3");
            return (true, null);
        }

        private static (bool, string?) NodeCatalogsAreScoped()
        {
            NodeEditorExampleViewModel baseEditor = new();
            GeometryEditorViewModel geometryEditor = new();

            HashSet<Type> baseTypes = [.. baseEditor.CatalogGroups
                .SelectMany(group => group.Entries)
                .Select(entry => entry.Registration.NodeType)];
            HashSet<Type> geometryTypes = [.. geometryEditor.CatalogGroups
                .SelectMany(group => group.Entries)
                .Select(entry => entry.Registration.NodeType)];

            Type[] shared =
            [
                typeof(FloatNode), typeof(AddNode), typeof(SubtractNode),
                typeof(MultiplyNode), typeof(DivideNode), typeof(ModuloNode),
                typeof(RoundNode), typeof(LerpNode), typeof(InverseLerpNode),
                typeof(DotProductNode), typeof(CrossProductNode),
                typeof(SinNode), typeof(CosNode), typeof(TangentNode),
                typeof(AsinNode), typeof(AcosNode), typeof(AtanNode),
                typeof(Vector3Node), typeof(Vector4Node), typeof(ColorNode),
                typeof(QuaternionToEulerNode), typeof(EulerToQuaternionNode),
                typeof(SplitVector3Node),
            ];
            foreach (Type type in shared)
            {
                if (!baseTypes.Contains(type)) return (false, $"base editor is missing {type.Name}");
                if (!geometryTypes.Contains(type)) return (false, $"geometry editor is missing {type.Name}");
            }

            foreach (Type type in baseTypes)
            {
                if (typeof(IDsdfGeometryNode).IsAssignableFrom(type))
                    return (false, $"base editor exposes geometry node {type.Name}");
                if (type == typeof(GeometryOutputNode) || type == typeof(GeometryParameterNode))
                    return (false, $"base editor exposes geometry helper {type.Name}");
            }

            int geometryCount = geometryTypes.Count(type => typeof(IDsdfGeometryNode).IsAssignableFrom(type));
            if (geometryCount != 34)
                return (false, $"geometry editor exposes {geometryCount} geometry nodes instead of 34");
            if (!geometryTypes.Contains(typeof(GeometryOutputNode)))
                return (false, "geometry editor is missing the Geometry Output node");
            if (!geometryTypes.Contains(typeof(GeometryParameterNode)))
                return (false, "geometry editor is missing the Control node");
            if (!geometryTypes.Contains(typeof(DsdfUnionNode)))
                return (false, "geometry editor is missing the merged Boolean node");
            if (!geometryTypes.Contains(typeof(DsdfOnionNode)) ||
                !geometryTypes.Contains(typeof(DsdfSliceNode)))
                return (false, "geometry editor is missing the Onion or Slice modifier node");

            // Exactly one material operator and no duplicate catalog entries. There is one
            // Set Material node; the starter graph must not create a second "Material"
            // node type or menu entry.
            List<NodeCatalogEntryViewModel> geometryEntries = [.. geometryEditor.CatalogGroups
                .SelectMany(group => group.Entries)];
            if (geometryEntries.Count(entry => entry.Registration.NodeType == typeof(DsdfSetMaterialNode)) != 1)
                return (false, "the geometry catalog should contain exactly one Set Material node");
            if (geometryEntries.GroupBy(entry => entry.TypeId).Any(group => group.Count() > 1))
                return (false, "the geometry catalog contains duplicate node registrations");
            return (true, null);
        }

        private static (bool, string?) MergedBooleanRoundTrip()
        {
            foreach ((uint opcode, BooleanOperation operation) in new[]
                     {
                         (DsdfOpcode.Subtract, BooleanOperation.Subtract),
                         (DsdfOpcode.Intersect, BooleanOperation.Intersect),
                     })
            {
                DsdfDocument document = new();
                int a = document.Emit(DsdfOpcode.Sphere, [1f]);
                int b = document.Emit(DsdfOpcode.Box, [0.5f, 0.5f, 0.5f]);
                document.Root = document.Emit(opcode, [], [a, b]);
                DsdfImportResult imported = DsdfGraphConverter.Import(document);
                DsdfUnionNode? merged = imported.Graph.Nodes.OfType<DsdfUnionNode>().FirstOrDefault();
                if (merged is null)
                    return (false, $"opcode 0x{opcode:X4} did not import as the merged Boolean node");
                if (merged.Operation != operation)
                    return (false, $"opcode 0x{opcode:X4} imported with operation {merged.Operation}");
                if (merged.ExportOpcode != opcode)
                    return (false, $"merged node exports opcode 0x{merged.ExportOpcode:X4} instead of 0x{opcode:X4}");

                DsdfExportResult exported = DsdfGraphConverter.Export(imported.Graph, "Merged boolean", null, null);
                if (!exported.Document.Nodes.Any(node => node.Opcode == opcode))
                    return (false, $"opcode 0x{opcode:X4} did not survive the graph round trip");

                NodeGraph restored = NodeGraphSerializer.Deserialize(
                    NodeGraphSerializer.Serialize(imported.Graph));
                DsdfUnionNode? restoredBoolean = restored.Nodes.OfType<DsdfUnionNode>().FirstOrDefault();
                if (restoredBoolean is null || restoredBoolean.Operation != operation)
                    return (false, $"opcode 0x{opcode:X4} did not survive native graph serialization");
            }
            return (true, null);
        }

        private static (bool, string?) MathToGeometryParameterCoercion()
        {
            NodeGraph graph = new("math-to-geometry");
            Vector3Node a = new();
            a.Inputs[0].DefaultValue = 1f;
            a.Inputs[1].DefaultValue = 2f;
            a.Inputs[2].DefaultValue = 3f;
            Vector3Node b = new();
            AddNode add = new();
            DsdfRoundedBoxNode box = new();
            GeometryOutputNode output = new();
            graph.AddNode(a);
            graph.AddNode(b);
            graph.AddNode(add);
            graph.AddNode(box);
            graph.AddNode(output);
            if (!graph.TryConnect(a.Outputs[0], add.FindPort("A", NodePortDirection.Input),
                    out _, out string? error) ||
                !graph.TryConnect(b.Outputs[0], add.FindPort("B", NodePortDirection.Input),
                    out _, out error) ||
                !graph.TryConnect(add.Outputs[0],
                    box.FindPort("Half Extents", NodePortDirection.Input), out _, out error) ||
                !graph.TryConnect(box.Outputs[0],
                    output.FindPort("SDF", NodePortDirection.Input), out _, out error))
                return (false, error);

            DsdfExportResult exported = DsdfGraphConverter.Export(graph, "Math to geometry", null, null);
            DsdfNode? roundedBox = exported.Document.Nodes
                .FirstOrDefault(node => node.Opcode == DsdfOpcode.RoundedBox);
            if (roundedBox is null)
                return (false, "the rounded box was not exported");
            if (roundedBox.Parameters.Length < 3 ||
                MathF.Abs(roundedBox.Parameters[0] - 1f) > 1e-5f ||
                MathF.Abs(roundedBox.Parameters[1] - 2f) > 1e-5f ||
                MathF.Abs(roundedBox.Parameters[2] - 3f) > 1e-5f)
                return (false, $"box parameters did not receive the vector math result ({string.Join(", ", roundedBox.Parameters)})");
            return (true, null);
        }

        private static (bool, string?) ColorAttributeMarksColors()
        {
            IReadOnlyList<NodePropertyDescriptor> material = NodeReflection.GetProperties(typeof(DsdfSetMaterialNode));
            NodePropertyDescriptor? baseColor = material.FirstOrDefault(property => property.Name == "BaseColor");
            NodePropertyDescriptor? emission = material.FirstOrDefault(property => property.Name == "Emission");
            if (baseColor is null || emission is null) return (false, "material colour properties are missing");
            if (!baseColor.IsColor || !emission.IsColor)
                return (false, "material colours are not marked with [Color]");

            IReadOnlyList<NodePropertyDescriptor> probe = NodeReflection.GetProperties(typeof(ColorProbeNode));
            NodePropertyDescriptor? plain = probe.FirstOrDefault(property => property.Name == "Plain");
            NodePropertyDescriptor? tint = probe.FirstOrDefault(property => property.Name == "Tint");
            if (plain is null || tint is null) return (false, "colour probe properties are missing");
            if (plain.IsColor) return (false, "an unmarked float4 property was classified as a colour");
            if (!tint.IsColor) return (false, "a [Color] float4 property was not classified as a colour");
            return (true, null);
        }

        private sealed class ColorProbeNode : Node
        {
            [NodeProperty]
            public float4 Plain { get; set; }

            [NodeProperty]
            [Components.FieldAttributes.Color]
            public float4 Tint { get; set; }

            public override object? Evaluate(NodeEvaluationContext context, NodePort? output) => null;
        }

        private static bool SaveBgraPng(byte[] bgra, int width, int height, string path, out int litPixels)
        {
            using SKBitmap bitmap = new(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque));
            byte[] rgba = new byte[bgra.Length];
            litPixels = 0;
            for (int i = 0; i < bgra.Length; i += 4)
            {
                byte b = bgra[i], g = bgra[i + 1], r = bgra[i + 2];
                rgba[i] = r;
                rgba[i + 1] = g;
                rgba[i + 2] = b;
                rgba[i + 3] = 255;
                if ((r + g + b) / 3 > 24) litPixels++;
            }
            System.Runtime.InteropServices.Marshal.Copy(rgba, 0, bitmap.GetPixels(), rgba.Length);
            using SKImage image = SKImage.FromBitmap(bitmap);
            using SKData data = image.Encode(SKEncodedImageFormat.Png, 90);
            using FileStream stream = File.OpenWrite(path);
            data.SaveTo(stream);
            return new FileInfo(path).Length > 0;
        }

        private static (bool, string?) ComputePreviewRenders()
        {
            bool ready = DsdfComputePreview.WarmUpAsync().GetAwaiter().GetResult();
            if (!ready)
                return (false, "GPU preview unavailable: " + (DsdfComputePreview.Error ?? "unknown error"));

            DsdfDocument frog = DsdfReader.ReadFile(Path.Combine(assetDirectory, "frog.dsdf")).Document;
            if (!DsdfPreviewProgram.TryBuild(frog, out DsdfPreviewProgram? program, out string? reason))
                return (false, "could not flatten the frog for the GPU preview: " + reason);
            if (program is null) return (false, "null GPU program");

            GeometryPreviewCamera camera = PreviewCamera(0.55f, 0.28f, 4.2f, new float3(0f, 0.5f, 0.05f));

            const int width = 304;
            const int height = 228;
            Stopwatch timer = Stopwatch.StartNew();
            if (!DsdfComputePreview.TryRender(program, camera, width, height,
                    out byte[]? pixels, out string? failure))
                return (false, failure ?? "GPU render failed");
            timer.Stop();
            if (pixels is null) return (false, "GPU render returned no pixels");

            int litPixels = 0;
            for (int i = 0; i < pixels.Length; i += 4)
            {
                int luminance = (pixels[i] + pixels[i + 1] + pixels[i + 2]) / 3;
                if (luminance > 30) litPixels++;
            }
            Console.WriteLine($"    GPU preview: {width}x{height} took {timer.ElapsedMilliseconds} ms " +
                              $"({program.Nodes.Length} instructions, {program.MaxStackDepth} stack, " +
                              $"{litPixels} lit pixels)");

            // A second dispatch should reuse the compiled shader and the output texture.
            timer.Restart();
            if (!DsdfComputePreview.TryRender(program, camera, width, height, out _, out failure))
                return (false, failure ?? "second GPU render failed");
            timer.Stop();
            Console.WriteLine($"    GPU preview second frame: {timer.ElapsedMilliseconds} ms");

            foreach ((int w, int h) in new[] { (600, 500), (900, 700) })
            {
                timer.Restart();
                if (!DsdfComputePreview.TryRender(program, camera, w, h, out _, out failure))
                    return (false, failure ?? $"GPU render {w}x{h} failed");
                timer.Stop();
                Console.WriteLine($"    GPU preview {w}x{h}: {timer.ElapsedMilliseconds} ms");
            }

            // Simulate an orbit: a stream of frames at the Geometry Editor's actual
            // 2x-supersampled side-panel size. This is the hot path the preview loop
            // runs while the pointer drags over the image.
            const int orbitWidth = 606;
            const int orbitHeight = 504;
            const int orbitFrames = 20;
            timer.Restart();
            for (int frame = 0; frame < orbitFrames; frame++)
            {
                camera.Yaw += 0.02f;
                if (!DsdfComputePreview.TryRender(program, camera, orbitWidth, orbitHeight,
                        out _, out failure))
                    return (false, failure ?? "GPU orbit frame failed");
            }
            timer.Stop();
            double averageOrbitFrame = timer.Elapsed.TotalMilliseconds / orbitFrames;
            Console.WriteLine($"    GPU preview orbit: {orbitFrames} frames at {orbitWidth}x{orbitHeight} " +
                              $"averaged {averageOrbitFrame:0.0} ms/frame");
            if (averageOrbitFrame > 120)
                return (false, $"interactive GPU preview averaged {averageOrbitFrame:0.0} ms/frame");

            if (litPixels < width * height / 6)
                return (false, $"GPU preview only lit {litPixels} pixels");
            return (true, null);
        }

        private static (bool, string?) PreviewBrdfResponds()
        {
            bool ready = DsdfComputePreview.WarmUpAsync().GetAwaiter().GetResult();
            if (!ready) return (false, "GPU preview unavailable: " + (DsdfComputePreview.Error ?? "unknown"));

            static (double Average, byte[] Pixels) RenderMaterial(DsdfMaterial material)
            {
                DsdfDocument document = new();
                int sphere = document.Emit(DsdfOpcode.Sphere, [1f]);
                document.Materials.Add(material);
                document.Root = document.Emit(DsdfOpcode.SetMaterial, [0f], [sphere]);
                if (!DsdfPreviewProgram.TryBuild(document, out DsdfPreviewProgram? program, out string? reason) ||
                    program is null)
                    throw new InvalidOperationException(reason ?? "no GPU program");
                GeometryPreviewCamera camera = PreviewCamera(0.5f, 0.25f, 3.0f);
                if (!DsdfComputePreview.TryRender(program, camera, 128, 96,
                        out byte[]? pixels, out string? failure) || pixels is null)
                    throw new InvalidOperationException(failure ?? "GPU render failed");
                long sum = 0;
                int lit = 0;
                for (int i = 0; i < pixels.Length; i += 4)
                {
                    int luminance = (pixels[i] + pixels[i + 1] + pixels[i + 2]) / 3;
                    if (luminance < 20) continue;
                    sum += luminance;
                    lit++;
                }
                return (lit == 0 ? 0 : sum / (double)lit, pixels);
            }

            (double dielectricAverage, _) = RenderMaterial(new DsdfMaterial
            {
                BaseColor = new float4(0.2f, 0.4f, 0.9f, 1f),
                Metallic = 0f,
                Roughness = 0.8f,
            });
            (double metallicAverage, byte[] metallicPixels) = RenderMaterial(new DsdfMaterial
            {
                BaseColor = new float4(0.2f, 0.4f, 0.9f, 1f),
                Metallic = 1f,
                Roughness = 0.1f,
            });
            (double emissiveAverage, _) = RenderMaterial(new DsdfMaterial
            {
                BaseColor = new float4(0.2f, 0.4f, 0.9f, 1f),
                Metallic = 0f,
                Roughness = 0.8f,
                Emission = new float4(1.5f, 1.5f, 1.5f, 1f),
            });

            if (metallicPixels.Length == 0) return (false, "metallic render produced no pixels");
            if (Math.Abs(metallicAverage - dielectricAverage) < 0.5)
                return (false, $"metallic and dielectric renders look identical ({dielectricAverage:0.0} vs {metallicAverage:0.0})");
            if (emissiveAverage < dielectricAverage + 10)
                return (false, $"emission did not brighten the surface ({dielectricAverage:0.0} -> {emissiveAverage:0.0})");
            Console.WriteLine($"    BRDF averages: dielectric {dielectricAverage:0.0}, " +
                              $"metallic {metallicAverage:0.0}, emissive {emissiveAverage:0.0}");
            return (true, null);
        }

        private static (bool, string?) EditorDocumentActionsRoundTrip()
        {
            string outputDirectory = ArtifactDirectory();
            Directory.CreateDirectory(outputDirectory);
            string path = Path.Combine(outputDirectory, "editor-roundtrip.dsdf");

            GeometryEditorViewModel editor = new();
            if (!editor.HasDocumentTransfer) return (false, "Geometry Editor does not expose document transfer");
            if (!editor.ExportDocument(path)) return (false, "ExportDocument failed: " + editor.StatusText);
            if (!File.Exists(path) || new FileInfo(path).Length == 0)
                return (false, "ExportDocument produced no file");
            DsdfDocument exported = DsdfReader.ReadFile(path).Document;
            if (exported.Nodes.Count == 0) return (false, "exported document has no nodes");
            if (exported.Materials.Count == 0) return (false, "exported starter document has no materials");

            GeometryEditorViewModel importedEditor = new();
            if (!importedEditor.ImportDocument(path))
                return (false, "ImportDocument failed: " + importedEditor.StatusText);
            if (importedEditor.Graph.Nodes.OfType<GeometryOutputNode>().Count() != 1)
                return (false, "imported graph has no geometry output node");
            if (!importedEditor.Graph.Nodes.Any(node => node is IDsdfGeometryNode))
                return (false, "imported graph has no geometry operators");

            GeometryEditorViewModel frogEditor = new();
            if (!frogEditor.ImportDocument(Path.Combine(assetDirectory, "frog.dsdf")))
                return (false, "could not import the frog asset through the editor: " + frogEditor.StatusText);
            if (!frogEditor.Graph.Name.Contains("Demo Frog", StringComparison.OrdinalIgnoreCase))
                return (false, $"imported graph name '{frogEditor.Graph.Name}' did not use the document meta name");
            int frogNodes = frogEditor.Graph.Nodes.Count(node => node is IDsdfGeometryNode);
            if (frogNodes != 146) return (false, $"editor imported {frogNodes} geometry nodes, expected 146");
            return (true, null);
        }

        private static DsdfDocument BuildAllOperatorsDocument()
        {
            DsdfDocument doc = new();
            doc.Metadata.Name = "All Operators";
            doc.Metadata.Author = "GeometryTest";
            doc.Metadata.License = "CC0-1.0";
            doc.Bounds = new DsdfBounds(new float3(-4f, -4f, -4f), new float3(4f, 4f, 4f));
            doc.Materials.Add(new DsdfMaterial { Name = "default", BaseColor = new float4(0.2f, 0.7f, 0.3f, 1f) });

            int sphere = doc.Emit(DsdfOpcode.Sphere, [1f]);
            int box = doc.Emit(DsdfOpcode.Box, [0.5f, 0.5f, 0.5f]);
            int rounded = doc.Emit(DsdfOpcode.RoundedBox, [0.5f, 0.5f, 0.5f, 0.1f]);
            int torus = doc.Emit(DsdfOpcode.Torus, [0.6f, 0.2f]);
            int cylinder = doc.Emit(DsdfOpcode.Cylinder, [0.4f, 0.5f]);
            int capsule = doc.Emit(DsdfOpcode.Capsule, [0.25f, 0.5f]);
            int cone = doc.Emit(DsdfOpcode.Cone, [0.5f, 0.5f]);
            int plane = doc.Emit(DsdfOpcode.Plane, [0f, 1f, 0f, 0f]);
            int ellipsoid = doc.Emit(DsdfOpcode.Ellipsoid, [0.5f, 0.3f, 0.7f]);
            int pyramid = doc.Emit(DsdfOpcode.Pyramid, [0.6f]);
            int prism = doc.Emit(DsdfOpcode.HexPrism, [0.5f, 0.5f]);
            int link = doc.Emit(DsdfOpcode.Link, [0.6f, 0.2f, 0.1f]);
            int translated = doc.Emit(DsdfOpcode.Translate, [0.1f, 0.2f, 0.3f], [sphere]);
            int rotated = doc.Emit(DsdfOpcode.Rotate, [0f, 0.3826834f, 0f, 0.9238795f], [box]);
            int scaled = doc.Emit(DsdfOpcode.Scale, [1f, 2f, 1f], [torus]);
            int mirrored = doc.Emit(DsdfOpcode.Mirror, [5f], [capsule]);
            int union = doc.Emit(DsdfOpcode.Union, [], [translated, rotated]);
            int smoothUnion = doc.Emit(DsdfOpcode.SmoothUnion, [0.2f], [union, scaled]);
            int subtract = doc.Emit(DsdfOpcode.Subtract, [], [smoothUnion, torus]);
            int smoothSubtract = doc.Emit(DsdfOpcode.SmoothSubtract, [0.1f], [subtract, cylinder]);
            int intersect = doc.Emit(DsdfOpcode.Intersect, [], [smoothSubtract, rounded]);
            int smoothIntersect = doc.Emit(DsdfOpcode.SmoothIntersect, [0.1f], [intersect, mirrored]);
            int unionList = doc.Emit(DsdfOpcode.UnionList, [], [smoothIntersect, cone, plane, ellipsoid]);
            int smoothList = doc.Emit(DsdfOpcode.SmoothUnionList, [0.15f], [unionList, pyramid, prism, link]);
            int round = doc.Emit(DsdfOpcode.Round, [0.05f], [smoothList]);
            int shell = doc.Emit(DsdfOpcode.Shell, [0.02f], [round]);
            int onion = doc.Emit(DsdfOpcode.Onion, [0.04f, 0.2f, 3f], [shell]);
            int slice = doc.Emit(DsdfOpcode.Slice, [0f, 1f, 0f, 0.1f], [onion]);
            int noise = doc.Emit(DsdfOpcode.DisplaceNoise, [0.03f, 4f, 3f, 7f], [slice]);
            int twisted = doc.Emit(DsdfOpcode.Twist, [0.5f], [noise]);
            int elongated = doc.Emit(DsdfOpcode.Elongate, [0.2f, 0f, 0f], [twisted]);
            int repeated = doc.Emit(DsdfOpcode.RepeatCartesian, [2f, 2f, 2f], [elongated]);
            int radial = doc.Emit(DsdfOpcode.RepeatRadial, [6f, 0.8f, 1f], [repeated]);
            int mandelbulb = doc.Emit(DsdfOpcode.Mandelbulb, [8f, 12f, 2f]);
            int menger = doc.Emit(DsdfOpcode.MengerSponge, [1f, 3f, 4f]);
            int mandelbox = doc.Emit(DsdfOpcode.Mandelbox, [2f, 0.5f, 1f, 8f]);
            int material = doc.Emit(DsdfOpcode.SetMaterial, [0f], [radial]);
            int fractalUnion = doc.Emit(DsdfOpcode.SmoothUnion, [0.1f], [material, mandelbulb]);
            int finalUnion = doc.Emit(DsdfOpcode.SmoothUnion, [0.1f], [fractalUnion, menger]);
            doc.Root = doc.Emit(DsdfOpcode.SmoothUnion, [0.1f], [finalUnion, mandelbox]);

            DsdfControl control = new("size", 0.5f, 0f, 2f);
            control.Targets.Add(new DsdfControlTarget(sphere, 0));
            doc.Controls.Add(control);
            return doc;
        }

        private static string ArtifactDirectory()
        {
            string? directory = AppContext.BaseDirectory;
            for (int i = 0; i < 8 && directory is not null; i++)
            {
                if (File.Exists(Path.Combine(directory, "DivisionEngine.sln")))
                    return Path.Combine(directory, "artifacts", "geometry-editor");
                directory = Path.GetDirectoryName(directory.TrimEnd(Path.DirectorySeparatorChar));
            }
            return Path.Combine(Environment.CurrentDirectory, "artifacts", "geometry-editor");
        }
    }
}
