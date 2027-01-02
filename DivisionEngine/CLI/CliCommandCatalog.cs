//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using DivisionEngine.Rendering;

namespace DivisionEngine.Editor;

/// <summary>
/// One top-level command exposed by <c>DivisionEngine.Editor.exe --cli</c>.
/// </summary>
/// <remarks>
/// The catalog is the single source of truth for command names, dispatch and the
/// help text produced by <c>--cli help</c>. The console window reads the same list
/// for its command-reference dialog, so a new CLI command is discoverable in both
/// places as soon as it is added here.
/// </remarks>
internal sealed class CliCommandInfo(
    string name,
    string usage,
    string summary,
    string[] details,
    Func<string[], bool>? run,
    params string[] aliases)
{
    /// <summary>Canonical command name, without the <c>--cli</c> prefix.</summary>
    public string Name { get; } = name;

    /// <summary>Short usage line shown in the command reference.</summary>
    public string Usage { get; } = usage;

    /// <summary>One-line description shown in the command reference and help.</summary>
    public string Summary { get; } = summary;

    /// <summary>Extra help lines printed under the summary by <c>--cli help</c>.</summary>
    public IReadOnlyList<string> Details { get; } = details;

    /// <summary>Entries with no handler are handled specially by the dispatcher.</summary>
    public Func<string[], bool>? Run { get; } = run;

    /// <summary>Alternative names accepted by the dispatcher.</summary>
    public IReadOnlyList<string> Aliases { get; } = aliases;

    /// <summary>How the command is typed in the console terminal.</summary>
    public string Invocation => $"--cli {Name}";

    /// <summary>Aliases formatted for display, or an empty string.</summary>
    public string AliasLabel => Aliases.Count == 0 ? string.Empty : string.Join(", ", Aliases);

    /// <summary>Whether <paramref name="command"/> names this command or one of its aliases.</summary>
    public bool Matches(string command) =>
        Name.Equals(command, StringComparison.OrdinalIgnoreCase) ||
        Aliases.Any(alias => alias.Equals(command, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// The complete top-level Division CLI command set. This is the one place commands
/// are registered for dispatch, help output and the console's command reference.
/// </summary>
internal static class CliCommandCatalog
{
    /// <summary>Every top-level command, in help order.</summary>
    public static IReadOnlyList<CliCommandInfo> All { get; } =
    [
        new(
            "animationtest",
            "animationtest [--ui] [--out <dir>]",
            "Animation timeline checks: field catalog, keying, binding, preview, playback and serialization; add --ui for the window UI.",
            [
                "Options: --ui          also build and screenshot the real Animation window",
                "         --out <dir>   artifact directory (default artifacts/animation)",
                "Exits 1 on failure.",
            ],
            AnimationTest.Run),
        new(
            "aotest",
            "aotest [--width N] [--height N] [--out-dir <dir>]",
            "Self-ambient-occlusion checks: concave torus, convex control and AO amount zero.",
            [
                "Options: --width N --height N --out-dir <dir> (default artifacts/ao)",
                "Renders the torus with self-AO off, SDF-sample and ray-marched, then checks",
                "both estimators darken the concave case, the AO amount zero path is inert,",
                "and a convex sphere never self-occludes. Exits 1 on failure.",
            ],
            AOTest.Run),
        new(
            "arealighttest",
            "arealighttest [--scene all|sphere|rect|mix|demo] [--width N] [--height N]",
            "Area-light numeric checks: spherical shadows, rectangular lights and light-rig additivity; --scene demo is an explicit capture-only scene.",
            [
                "Options: --scene all|sphere|rect|mix|demo --width N --height N --out-dir <dir>",
                "         all = the sphere + rect + mix numeric gates; --scene demo writes images only (explicit capture)",
                "         --samples N --denoise 0|1   (demo scene only)",
                "Exits 1 on failure.",
            ],
            AreaLightTest.Run),
        new(
            "assettest",
            "assettest",
            "Asset move checks: GUIDs, metadata, conflicts, cached paths and drag payloads.",
            [
                "Verifies GUID/import-settings preservation, metadata consistency on disk and",
                "in memory, conflict/outside-Assets rejection, cached asset paths and drag",
                "payload encoding. Exits 1 on failure.",
            ],
            AssetMoveTest.Run),
        new(
            "bench",
            "bench [--width N] [--height N] [--frames N] [--warmup N] [--move N] [--extra-objects N]",
            "Render frames offscreen and report frame times.",
            [
                "Options: --width N --height N --frames N --warmup N",
                "         --move N  (translate the camera N units per frame)",
                "         --extra-objects N  (add N shadow-casting SDF spheres for scaling tests)",
                "         --sky procedural | --sky-preset <name>  (force/choose the sky; see --cli help shot for preset names)",
                ..SharedRenderHelpLines(),
                "The bench JSON includes checkerboard=<true|false> (the effective state); --no-checkerboard",
                "and --checkerboard are per-invocation and override EngineSettings.CheckerboardRendering.",
            ],
            DivisionCLI.RunBench),
        new(
            "compare",
            "compare --a <golden.png> --b <candidate.png> [--tolerance N] [--diff <file>]",
            "Compare two PNG renders per channel (golden-image gate).",
            [
                "Options: --a <golden.png> --b <candidate.png> [--tolerance N] [--diff file.png]",
            ],
            DivisionCLI.RunCompare),
        new(
            "compute",
            "compute <info|list|compile|selftest> [options]",
            "DivisionCompute tooling: device info, shader listing, compilation and GPU self-test.",
            [
                "Subcommands: info, list, compile, selftest",
                "Run '--cli compute help' for the full option list.",
            ],
            DivisionComputeCLI.TryRun),
        new(
            "ctsstest",
            "ctsstest [--width N] [--height N] [--fixed-frame N] [--out <dir>]",
            "Compare CTSS edge quality against a supersampled reference.",
            [
                "Options: --width N --height N --fixed-frame N --out <dir>",
                "Exits 1 when CTSS touches <0.2% of pixels or does not reduce their error",
                "against the reference by 25%.",
            ],
            CtssTest.Run),
        new(
            "smaatest",
            "smaatest [--width N] [--height N] [--fixed-frame N] [--out <dir>]",
            "Compare SMAA edge quality against a supersampled reference.",
            [
                "Options: --width N --height N --fixed-frame N --out <dir>",
                "         --no-predication | --pred-threshold F --pred-scale F --pred-strength F",
                "Writes noaa.png, smaa.png, reference.png, edges.png and the SMAA edge/",
                "weight debug views under --out. Exits 1 when SMAA touches <0.2% of pixels",
                "or does not reduce their error against the reference.",
            ],
            SmaaTest.Run),
        new(
            "taatest",
            "taatest [--width N] [--height N] [--frames N] [--out <dir>]",
            "Compare temporal anti-aliasing convergence against a supersampled reference.",
            [
                "Options: --width N --height N --frames N (accumulated frames, default 16)",
                "         --out <dir>",
                "Writes noaa.png, taa.png, reference.png, edges.png, the TAA subpixel jitter",
                "and the motion/history debug views under --out. Exits 1 when TAA does not",
                "reduce edge error against the reference, or when accumulation does not",
                "converge (the last two frames must differ far less than the first two).",
            ],
            TaaTest.Run),
        new(
            "curvetest",
            "curvetest [--ui] [--out <file>]",
            "Headless animation-curve checks (evaluation, tangents, wrap and serialization); --ui renders the inspector field.",
            [
                "Options: --ui  also render the inspector field to --out <file>",
                "        (default artifacts/curve-field.png)",
            ],
            CurveTest.Run),
        new(
            "custompost",
            "custompost [--width N] [--height N]",
            "End-to-end custom post-process test with shader hot reload.",
            [
                "Options: --width N --height N",
                "Writes PNGs under artifacts/custom-post; exits 1 on failure.",
            ],
            CustomPostProcessTest.Run),
        new(
            "denoisetest",
            "denoisetest [options]",
            "Compare the unified denoiser against a converged reference.",
            [
                "Options: --width N --height N --fixed-frame N --spp N",
                "         --reference-spp N --glass-cutoff F --rough-cutoff F",
                "         --rough-sphere --no-temporal --motion --out <dir>",
                "         --no-gates --nan-test --donut-test",
            ],
            DenoiseTest.Run),
        new(
            "enabledtest",
            "enabledtest [--ui] [--render] [--out <dir>]",
            "Enabled component checks: defaults, gating, serialization, audio and undo; add --ui/--render for the editor chrome and GPU draw checks.",
            [
                "Options: --ui          also drive and screenshot the real editor chrome",
                "         --render      run the GPU check that a disabled object is not drawn",
                "         --out <dir>   artifact directory (default artifacts/enabled)",
                "Exits 1 on failure.",
            ],
            EnabledTest.Run),
        new(
            "environmentdroptest",
            "environmentdroptest",
            "Environment texture-drop checks: material lookup, object ID picking and assignment.",
            [
                "Checks that a texture dropped on an object resolves the material field from",
                "the object ID buffer, prefers terrain materials, and records the assignment",
                "on the undo stack. Exits 1 on failure.",
            ],
            EnvironmentDropTest.Run),
        new(
            "fluidtest",
            "fluidtest [--width N] [--height N] [--out-dir <dir>] [--baseline-off <png>]",
            "Fire/smoke regression checks: presets, clone/serialization, off-state, determinism, pause/reset, diagnostics, colliders, terrain, debug AOVs.",
            [
                "Options: --width N --height N (general captures; off-state gate is 1280x720)",
                "         --out-dir <dir> (default artifacts/fire-smoke/fluidtest)",
                "         --baseline-off <png> (pre-change f32 no-clouds golden; default from recon)",
                "Checks authoring/serialization, byte-identical off-state, fixed-frame determinism,",
                "pause/reset/seed, on-demand solver diagnostics, analytic collider interaction,",
                "terrain floor sampling, all four presets and every debug view. Exits 1 on failure.",
            ],
            FluidTest.Run),
        new(
            "oceanfluidtest",
            "oceanfluidtest [--out-dir <dir>] [--pipeline]",
            "Ocean Fluid authoring/CLI checks: defaults, Clone, enum save/load round-trip, wake scene, strict --ocean-fluid* parsing/clamping/echo.",
            [
                "Options: --out-dir <dir> (default artifacts/ocean-fluid/oceanfluidtest)",
                "         --pipeline  also run the render-free RenderPipeline Ocean Fluid readback checks",
                "Checks OceanSettings defaults and Clone (all new fields), OceanFluidTarget.Clone, enum",
                "tokens through world save/load, old-save defaults, the --ocean-fluid-scene wake boat/camera/",
                "sky/ocean settings, strict --ocean-fluid* parsing (space and = forms, negative aliases,",
                "clamping, error cases), the one-line ocean-fluid: echo, and the ApplyOceanOptions allowlist",
                "exemption. Exits 1 on failure.",
            ],
            OceanFluidTest.Run),
        new(
            "ocean-spectrum",
            "ocean-spectrum [--cpu|--gpu|--parity] [--preset calm|breeze|swell|storm|windsea] [--resolution 256|512|1024] [--quality low|medium|high] [--out <dir>] [options]",
            "Six-cascade spectral ocean FFT: CPU reference vs GPU parity, raw dumps, previews, determinism and timings.",
            [
                "Options: --cpu | --gpu | --parity (default parity; --cpu runs without D3D12)",
                "         --preset calm|breeze|swell|storm|windsea (default swell)",
                "         --resolution 256|512|1024 (default 512 Medium) or --quality low|medium|high",
                "         c0..c2 geometric 256/512/1024; detail c3..c5 off/256/512 (normal-only)",
                "         --seed N  --time S (default 0)  --parity-time S (default time+2.5)",
                "         --model jonswap|pm|phillips  --wind-speed M/S  --fetch-m M  --swell-height M",
                "         --swell-period S  --swell-direction-deg DEG  --swell-spread-deg DEG",
                "         --chop C  --fold-start J0  --fold-softness S  --alignment A  --turbulence T",
                "         --gain-swell G --gain-wind G --gain-ripple G --gain-detail G",
                "         --out <dir> (default artifacts/ocean-fft/spectrum)  --timing-repeats N (default 5)",
                "Writes cascade<0..5>-{height,dispX,dispZ,slopeX,slopeZ,jacobian,fold}.f32, PNG previews",
                "(height, slope, fold, jacobian) and spectrum-stats.json; exits 1 on NaN, parity/determinism",
                "violations or invalid arguments.",
            ],
            OceanSpectrumCli.Run),
        new(
            "geometrytest",
            "geometrytest",
            "DSDF format, operator coverage and Geometry Editor round-trip checks.",
            [
                "Writes a round-tripped frog asset under artifacts/geometry-editor; exits 1",
                "on failure.",
            ],
            GeometryTest.Run),
        new(
            "dsdfscenetest",
            "dsdfscenetest [--width N] [--height N] [--out <dir>]",
            "DSDF scene import, instancing and exact-path rendering checks.",
            [
                "Imports a demo DSDF into a temporary project, instances it in a scene,",
                "checks the flattened GPU program and renders before/after frames.",
                "Options: --width N --height N --out <dir>",
                "Exits 1 on failure.",
            ],
            DSDFSceneTest.Run),
        new(
            "minmaxtest",
            "minmaxtest [--ui] [--out <dir>]",
            "MinMaxRange vector-field checks: attributes, clamping and all five types; add --ui for the Properties window.",
            [
                "Options: --ui          also render the real Properties window offscreen",
                "         --out <dir>   artifact directory (default artifacts/minmax-range)",
                "Exits 1 on failure.",
            ],
            MinMaxRangeTest.Run),
        new(
            "propertiestest",
            "propertiestest [--ui] [--out <dir>]",
            "Properties window field checks: live slider/number sync, range clamping, undo and natural wrapping labels; add --ui for screenshots.",
            [
                "Options: --ui          also render the Properties window at 280 and 420 px",
                "         --out <dir>   artifact directory (default artifacts/properties-fields)",
                "Exits 1 on failure.",
            ],
            PropertiesFieldTest.Run),
        new(
            "nodetest",
            "nodetest",
            "Headless node graph checks (registry, typing, evaluation and serialization).",
            [
                "Checks the registry, typed connections, evaluation, cycle rejection and",
                "serialization; exits 1 on failure.",
            ],
            NodeGraphTest.Run),
        new(
            "primitivetest",
            "primitivetest [--width N] [--height N] [--out-dir <dir>]",
            "Render the SDF primitive components, including ellipsoid, hex prism and link.",
            [
                "Options: --width N --height N --out-dir <dir>",
                "Writes PNGs under artifacts/primitives; exits 1 on failure.",
            ],
            PrimitiveTest.Run),
        new(
            "repetitiontest",
            "repetitiontest [--cpu-only] [--width N] [--height N] [--out-dir <dir>]",
            "Generic SDF domain repetition checks: components, DTO bounds and rendered copies.",
            [
                "Checks SDFBoxRepeat and SDFRotationalRepeat discovery, serialization and DTO",
                "packing, then renders limited/infinite box and rotational repetition for",
                "primitives and DSDF instances (including per-leaf DSDF materials).",
                "Options: --cpu-only   skip project setup and rendering",
                "         --width N --height N --out-dir <dir> (default artifacts/repetition)",
                "Exits 1 on failure.",
            ],
            RepetitionTest.Run),
        new(
            "posttest",
            "posttest [--width N] [--height N] [--out <dir>] [--ui]",
            "Lens distortion, chromatic aberration and colour-curve checks; --ui also renders the inspector previews.",
            [
                "Options: --width N --height N --out <dir> --ui",
                "        (--ui also renders the PostProcessing inspector offscreen)",
                "Writes PNGs under artifacts/post-work; exits 1 on failure.",
            ],
            PostProcessTest.Run),
        new(
            "selftest",
            "selftest",
            "Headless regression checks (serialization, undo, matrix accessors and terrain noise).",
            [
                "Exits 1 on any failure.",
            ],
            args =>
            {
                CliArgs.Validate(args, Array.Empty<string>());
                return EngineSelfTest.Run();
            }),
        new(
            "scripttest",
            "scripttest [--out <dir>] [--project <dir>]",
            "Run the script pipeline end-to-end or compile a specific project.",
            [
                "Options: --out <dir>  (artifacts directory, default artifacts/script-pipeline)",
                "         --project <dir>  import the .cs files from an existing project",
                "                          instead of running the generated test suite",
            ],
            ScriptPipelineTest.Run),
        new(
            "shadowtest",
            "shadowtest [--scene soft|colored|point]",
            "Render a shadow scene and verify it numerically.",
            [
                "Options: --scene soft|colored|point",
                "         (colored checks glass tints combine; point checks occluders behind",
                "          a point light cannot cast shadows)",
            ],
            ShadowTest.Run),
        new(
            "terrain",
            "terrain <command> [options]",
            "Terrain tests, CPU/GPU bake conformance, streaming and capture.",
            [
                "Subcommands: unit, gputest, stream, glass, shot",
                "Run '--cli terrain help' for the full option list.",
            ],
            TerrainTest.Run),
        new(
            "shot",
            "shot [options]",
            "Render one frame of the default scene to a PNG.",
            [
                "Options: --sky <solid|gradient|hdri|procedural>  (default: Procedural, clouds off)",
                "         --sky-preset <clear-midday|golden-hour|pink-sunset|superstorm|blue-hour|high-cirrus|hazy-hills|clear-sky>",
                "         --sky-preset <fair-cumulus|overcast-stratus|alto-field|cirrus-veil|thunderhead>  (single-family profiles)",
                "         --sky-preset <crest-golden|crest-storm|crest-shore|crest-open>  (Crest look: low warm sun + golden path, overcast storm, tropical shore, opt-in open-sea video frame)",
                "         --out file  --fixed-frame N --seed N  (deterministic capture)",
                "         --fixed-frame also accepts --turn-per-frame DEG, --move-per-frame M|x,y,z, --move-from-frame N,",
                "                                     --shot-frames DIR and --shot-stride N",
                ..ShotDebugModeHelpLines(),
                ..SharedRenderHelpLines(),
                "         --no-terrain  (remove terrain from the default scene)",
                "         --terrain-infinite  (switch the default terrain to the streamed infinite clipmap)",
                "         --grass / --no-grass  (terrain grass blades on every terrain material)",
                "         --show-bounds  (draw object bounds, terrain bounds and the traversal grid overlay)",
                "         --grid [--grid-plane 0|1|2]  (draw the editor gridlines; 0 = XZ, 1 = XY, 2 = YZ; editor overlay only)",
                "         --reload-shaders  (drop compiled shaders mid-capture)",
            ],
            DivisionCLI.RunShot),
        new(
            "windowtest",
            "windowtest",
            "Dockable window layout checks (dock tree, splits, floating groups and layouts).",
            [
                "Covers the dock tree, splits, floating groups, drop geometry, built-in layout",
                "presets, custom layouts and project persistence; exits 1 on failure.",
            ],
            WindowTest.Run),
        new(
            "worldtest",
            "worldtest [--ui] [--out <dir>]",
            "World asset checks (creation, save state, migration); add --ui for the World window.",
            [
                "Options: --ui          also render the World window offscreen",
                "         --out <dir>   artifact directory (default artifacts/worlds)",
                "Exits 1 on failure.",
            ],
            WorldTest.Run),
        new(
            "multiworldtest",
            "multiworldtest [--ui] [--out <dir>]",
            "Additive multi-world checks (loaded set, scoped systems, combined renderer, play mode); add --ui for the World window.",
            [
                "Options: --ui          also render the World window with two worlds offscreen",
                "         --out <dir>   artifact directory (default artifacts/multiworld)",
                "Exits 1 on failure.",
            ],
            MultiWorldTest.Run),
        new(
            "newprojecttest",
            "newprojecttest",
            "File > New checks (saves the project, resets the editor and rebinds the renderer).",
            [
                "Verifies that New writes the open project, restores the default world and",
                "layout, clears editor state and makes the renderer draw the new world.",
                "Exits 1 on failure.",
            ],
            NewProjectTest.Run),
        new(
            "welcometest",
            "welcometest [--out <dir>]",
            "Startup welcome checks (banner, version, links, recent projects and dismissal).",
            [
                "Options: --out <dir>   artifact directory (default artifacts/welcome)",
                "Builds the real welcome panel offscreen, verifies a click inside the panel",
                "does not close it while a click outside does, and checks the dimmed layer.",
                "Writes screenshots; exits 1 on failure.",
            ],
            WelcomeTest.Run),
        new(
            "recompile",
            "recompile [--project <dir>] [--verbose]",
            "Compile a Division project's scripts and report diagnostics.",
            [
                "Options: --project <dir>  project directory (default: current directory)",
                "         --verbose        include Info diagnostics",
                "Exits 1 when the project's scripts fail to compile.",
            ],
            ProjectDiagnosticsCLI.RunRecompile,
            "build"),
        new(
            "diagnostics",
            "diagnostics [--project <dir>] [--verbose]",
            "Compile a project and list its script diagnostics.",
            [
                "Options: --project <dir>  project directory (default: current directory)",
                "         --verbose        include Info diagnostics",
                "Exits 1 when the project's scripts fail to compile.",
            ],
            ProjectDiagnosticsCLI.RunDiagnostics,
            "diag"),
        new(
            "count",
            "count [--project <dir>] [--verbose]",
            "Compile a project and print in-memory log and diagnostic counts.",
            [
                "Options: --project <dir>  project directory (default: current directory)",
                "         --verbose        include Info diagnostics",
            ],
            ProjectDiagnosticsCLI.RunCount),
        new(
            "log",
            "log <open|dir>",
            "Open the editor log file or its directory.",
            [
                "Subcommands: open  open the newest editor log file",
                "             dir   open the editor log directory",
            ],
            ProjectDiagnosticsCLI.RunLog),
        new(
            "help",
            "help [command]",
            "Show this message, or one command's help.",
            [
                "Option: <command>  show the help for one command",
            ],
            null),
    ];

    private static readonly Dictionary<string, CliCommandInfo> Lookup = BuildLookup();

    /// <summary>
    /// Formats the categorized shader debug-view list for the shot command from the same
    /// table the Environment window uses. Numbers 7 and 8 are legacy aliases of the
    /// combined Light Contribution view; 10 is retired and absent from the selector.
    /// </summary>
    /// <summary>
    /// Options shared by bench and shot (sky/cloud, ocean, ocean fluid, fluid, atmosphere,
    /// post-processing, AA and shader overrides). Kept in one place so the two commands'
    /// help cannot drift; retired ocean flags are intentionally not listed.
    /// </summary>
    private static string[] SharedRenderHelpLines() =>
    [
        "         --width N --height N  --extra-objects N  (add N shadow-casting SDF spheres for scaling tests)",
        "         --pos x,y,z --look x,y,z  (camera framing for scene presets)",
        "         --clouds on|off | --no-clouds  (procedural clouds toggled independently of the atmosphere)",
        "         --cloud-quality low|medium|high  --cloud-layer-count 1..4  --cloud-coverage 0..1  --cloud-shadows on|off",
        "         --cloud-ms-octaves 1..8  --cloud-light-cone-tap-mult 1..4  (cloud-lighting tuning; defaults 4 / 2)",
        "         --cloud0..3-kind <cumulus|stratocumulus|stratus|altocumulus|cirrus|cumulonimbus>  (applies that kind's profile)",
        "         --cloud0..3-enabled on|off  --cloud0..3-coverage 0..1  --cloud0..3-density 0..3",
        "         --cloud0..3-altitude 0..20  --cloud0..3-thickness 0.2..12  --cloud0..3-scale 2..120",
        "         --cloud0..3-detail-scale 0.5..20  --cloud0..3-speed 0..10  --cloud0..3-seed -100..100",
        "         --cloud0..3-anisotropy 1..24  --cloud0..3-erosion 0..1  --cloud0..3-warp 0..1",
        "         --cloud0..3-lighting 0..1  --cloud0..3-steps 0..48  (0 = kind default)",
        "         --cloud0..3-anvil 0..1  (cumulonimbus anvil strength; profile default 1 for Cb, 0 otherwise)",
        "         --cloud-detail-wisp 0..1  --no-cloud-detail-wisp  (altocumulus wisp-detail blend; default .32, 0 = base detail path)",
        "         --cloud-ao on|off  (ambient-occlusion A/B switch; default on, off = single-sample ambient)",
        "         --cloud-aerial on|off  (cloud aerial-perspective A/B switch; default on)",
        "         --cloud-shape-v2 on|off  (cloud shape v2 A/B switch; default on, off = earlier shape model)",
        "         --cloud-res 0.5|0.75|1  (half-res cloud trace scale; default 1 = full-res; Resolve stays full)",
        "         --cloud-temporal 0..1|on|off | --no-cloud-temporal  --cloud-temporal-clip on|off  --cloud-temporal-depth on|off",
        "         --cloud-temporal-depth-tolerance F  --cloud-temporal-depth-weight F  --cloud-temporal-clip-k F  --cloud-history-weight-cap F",
        "         --lut-cadence 1|2|4  (atmosphere LUT cadence; default per tier: Low 2, Medium/High 1; 1 = every frame)",
        "         --sun-shafts 0..1 | --no-sun-shafts  (screen-space sun shafts; on by default: .5 all presets, golden-hour .60, pink-sunset .55, crest-golden .45, crest-storm .22, crest-shore .35, crest-open .85; 0 = off)",
        "         --orbit auto|on|off          (orbital-space ray march; auto at 75% atmosphere height)",
        "         --sky-ambient-gain N         (irradiance ambient gain; default 3)",
        "         --sun-dir x,y,z  (override the preset's suggested sun direction)",
        "         --atmosphere-aerial on|off  --atmosphere-aerial-strength 0..2  (aerial perspective A/B over Environment fields)",
        "         --atmosphere-exposure F  --atmosphere-aerosol F  --atmosphere-ozone F  --atmosphere-multiscatter F  --atmosphere-ground-albedo F",
        "         --sun-intensity F  --sun-color r,g,b  --sun-disc-size F  --sun-falloff F  (Environment look overrides applied after the sky preset)",
        "         --ocean on|off | --no-ocean  (ocean surface pass; on by default)",
        "         --ocean-quality low|medium|high (default high)  --ocean-seed 0..1000000  --ocean-level -1000..1000  (world-Y sea datum, metres; F3 wave shadows/sky visibility run only at very low grazing sun: full quality below ~7 deg, fading out by 15 deg and fully off at sun elevation >=15 deg; High 8 sun + 4x3 sky taps, Medium 4 + 4x2, Low tier off; see --ocean-wave-shadows)",
        "         --ocean-time-scale 0..4  --ocean-wave-scale 0..4  (wave AMPLITUDE scale; 0 = flat geometry, detail normals remain unless Detail Gain is 0; horizontal scale is below)",
        "         --ocean-wave-height 0..6  --ocean-wind-speed -1|0..40  --ocean-wind-direction-deg 0..360  (target total Hs 1.17 m; wind -1 = Environment wind strength in Auto / 10 m/s fallback in Off, default -1; heading 0 deg = +X, 90 = +Z; Off uses it, Auto follows Environment wind)",
        "         --ocean-reflection on|off | --no-ocean-reflection  --ocean-reflection-gain 0..2  --ocean-fresnel-cap 0.1..1  --ocean-reflection-roughness 0..1  (sky reflection; gain 1 = calibrated energy, Fresnel cap 1 = exact Schlick Fresnel with no clamp, lower values are art; reflection roughness blurs the sky lobe and SSR: 0 = crisp mirror, default 0.35)",
        "         --ocean-ssr on|off | --no-ocean-ssr  --ocean-ssr-strength 0..1  --ocean-ssr-max-distance 10..2000  (SDF-depth screen-space reflection of terrain/objects from the pre-water depth/colour snapshot; a miss, off, or a scene with no SDF geometry falls back to the sky LUT; default on, strength 1, 1000 m)",
        "         --ocean-refraction on|off | --no-ocean-refraction  (screen-space refraction: above water, refracts the view ray into water and traces the pre-water snapshot for genuinely submerged geometry/terrain, re-lighted for depth and composed with F5 in-water transport (physical, or the legacy art deep when --ocean-deep-color is set; misses/off-screen/no geometry fall back to the deep body); underwater, the Snell window traces the refracted above-water scene + cloud-inclusive sky, Fresnel/TIR shares trace submerged geometry via SSR, and direct underwater geometry is re-lit for the medium; off = legacy shallow-bottom/deep body and same-pixel/clear-sky Snell fallback; TIR/Fresnel reflection SSR stays on --ocean-ssr; default on)",
        "         --ocean-wave-shadows on|off | --no-ocean-wave-shadows  (F3 wave sun/sky shadows; default on; only active at very low grazing sun: full <=7 deg, fully off at >=15 deg; High 8 sun + 4x3 sky height taps; off = zero F3 height sampling)  --ocean-deep-color r,g,b (0..4 each; default calibrated deep-water body colour for the legacy body, also the windsea/old-art override; the opt-in F5 physical transport ignores it)  --ocean-sun-highlight-strength 0..4  (GGX sun glint)",
        "         --ocean-debug 0..14  (linear adopted-pixel views: 1 = effective reflection reflectance F_eff, unified foam alpha, 1; 2 = 1, pre.r, tHit/depthSpan; 3 = crest breaking, foldCore, crest source before contact merge; 4 = unified lace, erosion, foam alpha; 5 = SDF contact diagnostics on water (nearest distance/reach, closest object type/16, query valid); 6 = unified fresh, history, foam alpha; 7 = shore diagnostics: hitDepth, depthColumn, shoreBreak on water / wet-band weight on terrain and objects; 8 = SSR weight, SSR hit distance/64 m, SSR steps/28; 9 = above-water refraction: submerged hit valid, refracted water path/64 m, trace steps/44 (0 = miss/off); 10 = underwater transport: TIR/Fresnel reflection hit valid, reflection path/64 m, Snell/TIR flag (use an underwater camera); 11 = F3 wave visibility: wave sun self-shadow (cloud shadow excluded), diffuse-sky visibility V_sky, sun-horizon elevation/1.5708 rad (0 when F3 is off: Wave Shadows off, sun elevation >=15 deg, Low tier, or sun at/below the horizon; F3 runs only at very low grazing sun: full <=7 deg, fading to 0 at 15 deg, High 8 sun + 4x3 sky height taps => 1,1,0 when off); 12 = SSS: default legacy golden tint shows luma(legacyTint)/0.05 in B (R=G=0); with --ocean-sss-physical on shows physical F4/F4b: tau/(1+tau), chord/8 m (0 = no real chord), luma(sssAir)/0.05; 13 = F5 physical in-water transport: calibrated deep in-water luminance/0.3 (R; legacy placeholder in art mode), representative water path/200 m (G; refracted hit path or capped deep path), direct single-scatter fraction SS/(asym+SS) (B; 0 in legacy art mode); 14 = SDF coast wave response on water: applied wave-height multiplier (R), normalized SDF coast distance 0..1 (G; 1 = at/beyond reach or no field), coastline field query valid (B); capture with --no-post and deterministic fixed-frame rendering)",
        "         --ocean-scene open|horizon|shoreline|island|seascape  --ocean-time <seconds>  (camera + sea-datum scene presets; seascape = hero framing, not a wave source; --ocean-time pins the ocean clock)",
        "         --ocean-sea-state auto|off (default off)  --ocean-gust-strength 0..1  --ocean-gust-rate 0.01..0.5  --ocean-foam-coverage -1|0..1  (Sea State: Off = manual wind speed/heading, no gust; Auto = Environment wind + deterministic gust driving spectral Hs/heading/roughness; foam coverage target 0..1: 0 = no foam, 1 = every local and big crest is eligible (patterned lace/holes; troughs stay water), lower values select only the strongest crests; -1 = Auto from resolved U10/gust; 0 also turns off the shore band and surf breakers)",
        "         --ocean-coast-wave-strength 0..1  --ocean-coast-reach 1..500  --ocean-coast-wave-curve <Curve text>  (SDF coastline wave-height response, default on: all SDF surfaces (terrain, primitives, DSDF) are tested at sea level; the curve maps normalized distance (0 at contact, 1 at reach) to wave-height multiplier 0..1 and scales swell/wind-sea height, displacement, slopes, fold and foam; c2 ripples and c3-c5 micro detail retain more texture; strength 1 = full curve, 0 = off and restores legacy depth damping; reach default 12 m; default curve is 0.18 + 0.82*smoothstep (0.18 at contact, ~0.59 at half reach, 1.0 at reach; first key 0 gives a flat waterline); existing shore-break foam is kept active inside the inner coast band; empty/cleared curve = identity 1.0)",
        "         --ocean-shallow-tint 0..1  --ocean-shallow-depth 0.1..50  --ocean-shallow-color r,g,b (0..1)  --ocean-shore-fade 0..5  (depth testing is always on: water is a real 3D medium; shallow tint uses the water column; with terrain this also drives swash/run-up and breakers)",
        "         --ocean-wet-band on|off | --no-ocean-wet-band  --ocean-wet-band-strength 0..1  --ocean-wet-band-darkening 0..1  --ocean-wet-band-reflection 0..1  --ocean-wet-band-width 0.25..2  (above-water swash film on shoreline geometry; never applied below the local water surface; defaults on, strength 0.70, darkening 0.22, reflection 0.35, width 0.75)",
        "         --ocean-water-absorption r,g,b (0..20; default water a=0.30,0.070,0.020 1/m)  --ocean-water-scattering r,g,b (0..20; default water b=0.010,0.014,0.018 1/m)  --ocean-water-max-path 1..400  --ocean-sss-strength 0..0.5 (default 0.10; legacy golden crest-tint strength; 0 disables)  --ocean-sss-physical on|off  --ocean-sss-physical-strength 0..4 (opt-in F4/F4b physical crest SSS; default off; typical 1.0)  --ocean-sss-tint r,g,b (0..4)  --ocean-sss-base 0..4  --ocean-sss-sun 0..10  --ocean-sss-sun-falloff 1..16  (F5 physical in-water transport (OPT-IN; default is the legacy calibrated Deep Color body): extinction c = a + b, backscatter b_b = 0.5 * b, R_inf = 0.33 * b_b/(a + b_b), diffuse K_d = a + b_b; downwelling E_d0- = sunColor*sunIntensity*mu_air*(1 - R_sun)*sunVis + cloud-inclusive sky-irradiance LUT*(1 - R_sky)*skyVis (F3 visibility); sun beam exp(-c*z/mu_w) with the refracted sun cosine mu_w (beam compressed at entry), sky exp(-K_d*z); body L(d) = (1 - e^-K_d*d)*R_inf*E_d(z0)/pi + QSS-weighted analytic direct-sun single scatter (HG g = 0.82, refracted sun/view angles, beam compression) + e^-c*d*background, with ONE global calibration scalar on all in-scatter terms (background transmittance physical); z0 = surface for above-water/refracted/Snell/TIR paths, camera depth underwater; deep color is no longer a calibrated anchor: --ocean-deep-color / windsea select the LEGACY calibrated deepColor * lightTerm body (not physical); shallow bottom = --ocean-shallow-color * --ocean-shallow-tint; F4/F4b crest SSS (OPT-IN; --ocean-sss-physical on) = physical thin-crest transmission: a real heightfield chord through the crest (+Lw sun-travel, camera-refracted or horizontal crest thickness, shortest real exit within dmax), three IOP-driven air-side components: (A) backscatter single scatter (HG g=0.82 at the in-water sun/view angle), (B) forward/thin-slab transmission at the air-side sun-camera alignment (forward HG g=0.86, cosF clamped 0.92, one global geometry-coupling scalar 3.0 applied equally to all channels, not a tint), (C) sky single scatter along the chord (cloud-inclusive sky irradiance at the hit through the surface, isotropic 1/(2pi)); exact Fresnel at Q/P, beam compression, air-side n^2, F3b visibility/cloud at the far-side entry, small omega0*tau closure; teal comes from b, omega0 and exp(-c*d), no tint; the Jacobian-pinch Crest ScatterColour tint/base/sun/falloff flags are the DEFAULT golden tint again (active when --ocean-sss-physical is off; default 0.10); the physical F4/F4b model is opt-in via --ocean-sss-physical on with --ocean-sss-physical-strength (0..4, default 1.0); windsea preset sets legacy tint strength 0)",
        "         --ocean-foam 0..1 | --no-ocean-foam  --ocean-foam-threshold 0..1  --ocean-foam-softness 0.01..1  --ocean-foam-crest-start 0..2  --ocean-foam-crest-span 0.05..3  --ocean-foam-slope-start 0..2  --ocean-foam-slope-full 0.05..3  --ocean-foam-patch-scale 5..200  --ocean-foam-detail-scale 0.5..30  --ocean-foam-detail-strength 0..1  --ocean-foam-wind-stretch 1..8  --ocean-foam-bubbles 0..1  --ocean-foam-residual 0..1 (default 0 = off)  --ocean-foam-cap-scale 1..20  --ocean-foam-fade 0.05..4  --ocean-foam-drift 0..4  --ocean-foam-coverage-curve <Curve text> (x = raw coverage target 0..1, y = remapped coverage 0..1; default keeps low targets nearly direct (0.12 -> 0.12) and lifts the upper range (0.5 -> 0.53, 0.75 -> 0.84); empty/cleared = identity y = x; shape how sparse crest caps ramp into dense crest foam)  --ocean-shore-foam 0..1 | --ocean-contact-foam 0..1  --ocean-contact-reach 0.2..10  (default 2; --ocean-foam-shore-depth remains an alias)  (unified foam: crest-specific all-band c0-c5 source (per-band local crest peaks + big crests + micro slopes) + persistent foam history at 30 Hz (High 2048^2/512 m, Medium 512^2/256 m, Low 256^2/128 m); foam lingers/fades around wave backs at fade/s and drifts with wind; every lace/erosion/bubble/froth octave scrolls with its own cell-proportional speed so the pattern moves; world-anchored fixed-cell lace with a discrete power-of-two far LOD paints all scales from close-up to horizon without camera-centred rings; contact foam is driven by the nearest-object SDF distance at each water hit and applies to terrain, primitives and DSDF objects; the wet band is transparent swash-driven geometry shading; default master 1; storm preset enables sparse caps; softness only applies when threshold > 0)",
        "         --ocean-sun-glitter on|off | --ocean-glitter on|off | --no-ocean-sun-glitter | --no-ocean-glitter  --ocean-sun-glitter-strength 0..4  --ocean-sun-glitter-clamp 1..256  --ocean-wind-roughness 0..1  (Cox-Munk wind glitter; default on, strength 1 = physical BRDF; clamp is a firefly guard; off = GGX; --ocean-wind-roughness widens GGX)",
        "         --ocean-preset calm|breeze|swell|storm|windsea  (spectral authoring preset; sets calibrated wave/gain/look values; storm needs a raised camera; windsea is the opt-in low-camera open-sea look)",
        "         --ocean-spectrum-model jonswap|pm|phillips  --ocean-fetch-m 1000..500000  --ocean-swell-height 0..6  --ocean-swell-period 2..30  --ocean-swell-direction-deg 0..360  --ocean-swell-spread-deg 5..90  --ocean-alignment 0..1  --ocean-turbulence 0..1  --ocean-spectrum-chop 0..2",
        "         --ocean-fold-start -1..1  --ocean-fold-softness 0.01..1  --ocean-fold-foam 0..1  --ocean-gain-swell/wind/ripple/detail 0..4  --ocean-lod-bias 0.25..4  --ocean-normal-gain 0..3  (normal gain 1 = physical FFT slopes; above 1 is an artistic faceting boost)",
        "         --ocean-spectrum-horizontal-scale 0.25..4  --ocean-wavelength-scale-0..5 0.25..4  --ocean-width-scale-0..5 0.25..4  (master along-travel wavelength, per-band along wavelength, per-band widthwise/across-travel scale; c0 axis = swell, c1..c5 = wind; 1 = base)",
        "         --ocean-amplitude-curve <Curve text>  --ocean-wavelength-curve <Curve text>  (x = normalized band 0..1, y = multiplier; amplitude y^2 variance; empty/cleared = identity 1.0)",
        "         --ocean-shallow-wave-attenuation 0..1  --ocean-shallows-max-depth 1..100  --ocean-cloud-shadow 0..1  (cloud shadow = cloud-map transmittance on direct sunlight; the old non-physical trough/lee AO mask is retired; --ocean-shallow-wave-attenuation/--ocean-shallows-max-depth are the LEGACY terrain-depth damping fallback, active only when --ocean-coast-wave-strength is 0; surf break, swash/run-up and wet sand still use terrain depth; shallow response needs terrain)",
        "         --ocean-fluid on|off | --no-ocean-fluid  --ocean-fluid-scene wake  (bounded FLIP/APIC liquid + boat wake; off by default; requires the ocean pass)",
        "         --ocean-fluid-quality low|medium|high  --ocean-fluid-coupling on|off | --no-ocean-fluid-coupling  --ocean-fluid-foam on|off | --no-ocean-fluid-foam",
        "         --ocean-fluid-anchor x,y,z (fallback cage anchor; each axis clamped -10000..10000)  --ocean-fluid-debug none|ocean-only|flip-only|mask|feedback|pressure|particles",
        "         --ocean-fluid-paused on|off  --ocean-fluid-seed 0..1000000 (clamped)  --ocean-fluid-reset (bump reset token)  --ocean-fluid-diagnostics",
        "         Ocean Fluid echoes one ocean-fluid: line only when an --ocean-fluid* flag is present (enabled/ocean/active/quality/grid/particles/coupling/foam/anchor/debug/paused/seed/resetToken/scene/diagnostics)",
        "         --fluid off|custom|candle|campfire|chimney|explosion|steam  (fire/smoke; off by default)",
        "         --fluid-quality low|medium|high  --fluid-resolution 32..192  --fluid-scene campfire|chimney|candle|explosion|steam",
        "         --fluid-at x,y,z  --fluid-size x,y,z  --fluid-debug none|density|temperature|fuel|velocity|emission|transmittance|steps|divergence",
        "         --fluid-paused on|off  --fluid-seed N  --fluid-reset  --fluid-iterations 2..64  --fluid-substeps 1..4",
        "         --fluid-trace-scale 0.25..1  --fluid-view-steps 4..64  --fluid-no-ground  --fluid-no-terrain  --fluid-no-colliders",
        "--checkerboard on|off | --no-checkerboard  (editor-like checkerboard look capture; override for this run only)",
        "--readback sync|async  (colour readback mode; shot/fixed-frame/offscreen captures stay synchronous)",
        "         --bloom [--bloom-intensity 0..10 --bloom-threshold 0..2 --bloom-knee 0..1 --bloom-radius 0..20 --bloom-passes 1..8]  (standalone opt-in bloom; no --effects blur/grade; --effects --bloom still works)",
        "         --fxaa                       (fast approximate AA)",
        "         --no-fxaa                    (force FXAA off)",
        "         --fxaa-debug N               (1 = threshold, 2 = edge direction)",
        "         --ctss                       (cone-traced adaptive AA)",
        "         --no-ctss                    (force CTSS off)",
        "         --ctss-coverage N            (cone radius in pixels, default 1)",
        "         --ctss-debug N               (1 = edge map, 2 = coverage)",
        "         --smaa                       (subpixel morphological AA)",
        "         --smaa-threshold N           (edge threshold, default 0.1)",
        "         --smaa-steps N               (horizontal/vertical search steps, default 16)",
        "         --smaa-diag-steps N          (diagonal search steps, default 8)",
        "         --smaa-corner N              (corner rounding 0-100, default 25)",
        "         --smaa-debug N               (1 = SMAA edges, 2 = blend weights)",
        "         --smaa-no-predication        (disable depth-predicated edge thresholds)",
        "         --smaa-pred-threshold F      (relative depth change, default 0.1)",
        "         --smaa-pred-scale F          (predication threshold scale, default 1)",
        "         --smaa-pred-strength F       (threshold reduction at depth edges, default 0.4)",
        "         --no-smaa                    (force SMAA off)",
        "         --taa                        (temporal anti-aliasing)",
        "         --taa-jitter N               (subpixel jitter in pixels, 0-1, default 1)",
        "         --taa-history N              (previous-frame weight, 0.5-0.99, default 0.9)",
        "         --taa-clamp N                (history clip width in sigma, default 1.5)",
        "         --taa-sharpen N              (post-resolve sharpening, 0-1, default 0.25)",
        "         --taa-motion N               (how much motion lowers history, 0-1, default 0.5)",
        "         --taa-depth N                (relative depth change that weakens history, default 0.05)",
        "         --taa-debug N                (1 = motion/rejection, 2 = history weight)",
        "         --no-taa                     (force TAA off)",
        "         AA switches combine: e.g. --taa --smaa runs both in one frame.",
        "--self-ao off|sdf|raymarch   (self-ambient-occlusion estimator override)",
        "--no-post --no-denoise --no-fxaa --no-smaa --no-taa --no-ctss --no-ser --no-reflections --no-refractions",
        "         --spp N                      (primary samples per pixel, default 2)",
        "         --denoise-channel N          (1 = reflection, 2 = refraction, 3 = base)",
        "         --no-temporal                (disable temporal accumulation)",
        "--effects  (blur/vignette/chromatic aberration/grade bundle; --bloom stays opt-in)",
        "--shader-opt od|o1|o2|o3  (override the engine Shader Optimization Level)",
        "--shader-model cs_6_0..cs_6_9  (override the engine Shader Model)",
    ];

    private static string[] ShotDebugModeHelpLines()
    {
        const int perLine = 3;
        IReadOnlyList<RenderPipeline.DebugModeOption> options = RenderPipeline.DebugModeOptions;
        List<string> lines = ["         --debug-mode N  (SDF debug view; 7/8 alias 6, 10 retired):"];
        string? category = null;
        int onLine = 0;
        foreach (RenderPipeline.DebugModeOption option in options)
        {
            if (!string.Equals(category, option.Category, StringComparison.Ordinal))
            {
                category = option.Category;
                lines.Add("                          " + category + ":");
                onLine = 0;
            }
            string entry = $"{(int)option.Mode} = {option.Label}";
            if (onLine == 0) lines.Add("                            " + entry);
            else lines[^1] += ", " + entry;
            onLine++;
            if (onLine >= perLine) onLine = 0;
        }
        return [.. lines];
    }

    private static Dictionary<string, CliCommandInfo> BuildLookup()
    {
        Dictionary<string, CliCommandInfo> lookup = new(StringComparer.OrdinalIgnoreCase);
        foreach (CliCommandInfo command in All)
        {
            lookup[command.Name] = command;
            foreach (string alias in command.Aliases)
                lookup[alias] = command;
        }
        return lookup;
    }

    /// <summary>Finds a command by canonical name or alias.</summary>
    public static bool TryFind(string command, out CliCommandInfo info)
    {
        if (Lookup.TryGetValue(command, out CliCommandInfo? found))
        {
            info = found;
            return true;
        }

        info = null!;
        return false;
    }

    /// <summary>
    /// Builds the text printed by <c>--cli help</c>. Pass <paramref name="filter"/> to
    /// show only commands whose name, alias or summary contains it.
    /// </summary>
    public static string BuildHelpText(string? filter = null)
    {
        StringBuilder text = new();
        text.AppendLine("Division CLI");
        text.AppendLine();
        text.AppendLine("Usage:");
        text.AppendLine("  DivisionEngine.Editor.exe --cli <command> [options]");

        List<CliCommandInfo> matches = [];
        foreach (CliCommandInfo command in All)
        {
            if (filter is not null)
            {
                bool match = command.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                             command.Aliases.Any(alias => alias.Contains(filter, StringComparison.OrdinalIgnoreCase)) ||
                             command.Summary.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                             command.Usage.Contains(filter, StringComparison.OrdinalIgnoreCase);
                if (!match) continue;
            }
            matches.Add(command);
        }

        if (filter is null)
        {
            text.AppendLine();
            text.AppendLine("Commands:");
        }
        else
        {
            text.AppendLine();
            text.AppendLine(matches.Count == 0
                ? $"No commands match '{filter}'."
                : $"Commands matching '{filter}':");
        }

        const int column = 20;
        foreach (CliCommandInfo command in matches)
        {
            string label = command.Name;
            if (command.Aliases.Count > 0)
                label += $" ({string.Join(", ", command.Aliases)})";

            text.Append("  ");
            text.Append(label.PadRight(column));
            text.AppendLine(command.Summary);

            foreach (string detail in command.Details)
            {
                text.Append("  ");
                text.Append(' ', column);
                text.AppendLine(detail);
            }
        }

        if (filter is not null) return text.ToString();

        text.AppendLine();
        text.AppendLine("Nested command groups:");
        text.AppendLine("  compute   --cli compute help");
        text.AppendLine("  terrain   --cli terrain help");
        text.AppendLine();
        text.AppendLine("Deterministic capture (--fixed-frame N) renders exactly N frames at a fixed");
        text.AppendLine("1/60 s step with temporal jitter (checkerboard rendering) disabled and the");
        text.AppendLine("world RNG seeded, so every run produces identical pixels.");
        text.AppendLine();
        text.AppendLine("Examples:");
        text.AppendLine("  DivisionEngine.Editor.exe --cli bench --width 1280 --height 720 --frames 120");
        text.AppendLine("  DivisionEngine.Editor.exe --cli shot --fixed-frame 8 --width 1280 --height 720 --out golden.png");
        text.AppendLine("  DivisionEngine.Editor.exe --cli compare --a golden.png --b shot.png --tolerance 2");
        text.AppendLine("  DivisionEngine.Editor.exe --cli compute selftest");
        text.AppendLine("  DivisionEngine.Editor.exe --cli recompile --project path\\to\\project");
        return text.ToString();
    }
}
