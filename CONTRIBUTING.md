# Contributing to Division Engine

Thanks for looking. Division Engine is an alpha maintained by one person, and it is
deliberately opinionated: signed distance fields instead of meshes, shaders written in
C#, compute-driven rendering. Contributions that fit that direction are very welcome.
Contributions that fight it will probably be declined, and it's not personal.

## Before you start

- **Windows 10/11.** The renderer targets Direct3D 12 (feature level 11_0 and shader model 6.0
  are the baseline; work graphs need shader model 6.8 and Work Graphs Tier 1.0).
- **A D3D12-capable GPU.** Software rendering is far too slow for the raymarcher.
- **.NET 10 SDK.**
- **DXC**, delivered as a NuGet dependency of DivisionCompute (`Vortice.Dxc.Native`); no
  Windows SDK or `fxc.exe` is required. Shaders compile at runtime and the DXIL output is
  cached on disk as `.dxil`.

## Build and run

```powershell
dotnet build DivisionEngine.sln
dotnet run --project DivisionEngine\DivisionEngine.Editor.csproj
```

The project auto-detects a sibling `..\..\DivisionTranslate\DivisionCompute` checkout. To force
it, pass an absolute path: `-p:DivisionComputeProject=<path to DivisionCompute.csproj>`.
Without that sibling checkout (e.g. CI) the NuGet `NorthRoc.DivisionCompute` 1.0.0 package is
used; those builds define `DIVISIONCOMPUTE_PACKAGED`, which keeps the cloud samplers on their
manual 8-load trilinear path while every other API (including the async colour readback, the
fluid `Texture3D` sampling and the ocean-fluid atomics) comes from the package just as it does
from the sibling checkout. Force that path locally with `-p:UsePackagedDivisionCompute=true` (it
also uses the NuGet shader generator). The 1.0.0 package has no lazy pipeline-state API, so
packaged builds keep the SDF shader's pipeline states eager.

The first launch can look like a hang while the shader cache warms up. It isn't. DXC compile
time depends on the **Shader Optimization Level** selected in Settings ▸ Engine Settings
(default **O2**): on the development machine the six SDF kernels now take about 108 s wall
at O2 (the trimmed shader is 2.82 MB of DXIL across the six kernels; before the 2026-12
size trim it was 5.21 MB and ~421 s). D3D12 pipeline-state (PSO) creation is a separate
driver cost on first use: a cold O2 build of all six SDF kernels takes about 42 s with the
default memory-budgeted parallel PSO scheduler (workers auto, measured 6,000 MB budget; the
log prints the effective budget and worker count after the free-RAM clamp), down from
~341 s before the trim. The SDF shader now creates pipeline states lazily: the renderer
prepares only the kernels a frame dispatches on a background worker and skips frames until
they are ready, so a scene without CTSS, reflection or refraction never pays for those
kernels. The heavy atmosphere, cloud, sun-shaft, sky-detail and ocean shaders are also
compiled on background workers before the first frame, then the background preload warms
the rest of the shader cache. Later runs hit the driver's DXCache (per executable) and
create all six in ~60 ms. The editor task list shows each DXC kernel and the driver
pipeline-state phase, so the wait is visible.
O2 is the default; it is also ~1.5x faster than the old FXC/D3D11 path at 1280x720.

Keep the shader model at **cs_6_0** unless a shader specifically needs a newer model: on this
RTX 3060 the driver's cold PSO JIT at cs_6_2 was ~2.6x slower than cs_6_0 for the same
bytecode size and gave no runtime improvement, and large cs_6_2 PSO entries did not reliably
reload from the driver cache on later launches.

## The test scenes are the test suite

The rendering story is the CLI; there is no unit-test project. It renders fixed scenes and
writes reference images plus timing logs into `artifacts/`. Those scenes are the project's
real regression tests:

Every command accepts both `--flag value` and `--flag=value`. Missing or malformed option
values are errors, and commands with an enumerable option set (including `bench`, `shot`,
`compare` and the headless test commands) reject unknown options instead of silently
ignoring typos.

```powershell
DivisionEngine.Editor.exe --cli help          # list every command
DivisionEngine.Editor.exe --cli compute info  # D3D12 device, shader models, work graphs
DivisionEngine.Editor.exe --cli compute compile --no-create --verbose  # DXC compile (default O2)
DivisionEngine.Editor.exe --cli compute compile --no-create --opt0 --verbose  # fast Od compile
DivisionEngine.Editor.exe --cli compute selftest  # GPU/CPU probe checks
DivisionEngine.Editor.exe --cli selftest      # the broad one
DivisionEngine.Editor.exe --cli aotest        # self-ambient-occlusion (off / SDF samples / ray marched)
DivisionEngine.Editor.exe --cli ctsstest      # cone-traced supersampling
DivisionEngine.Editor.exe --cli smaatest      # subpixel morphological anti-aliasing
DivisionEngine.Editor.exe --cli taatest       # temporal anti-aliasing (quality and camera settings round-trip)
DivisionEngine.Editor.exe --cli denoisetest   # reflection/refraction denoiser
DivisionEngine.Editor.exe --cli arealighttest # area light soft shadows (numeric gates; --scene demo is capture-only)
DivisionEngine.Editor.exe --cli shadowtest
DivisionEngine.Editor.exe --cli nodetest      # node graph evaluation
DivisionEngine.Editor.exe --cli primitivetest # SDF primitive components, including ellipsoid, hex prism and link
DivisionEngine.Editor.exe --cli repetitiontest # generic SDF domain repetition components (box / rotational, primitives + DSDF)
DivisionEngine.Editor.exe --cli geometrytest  # DSDF format + Geometry Editor (nodes, graph import/export, preview)
DivisionEngine.Editor.exe --cli windowtest    # dock layouts, built-in presets, custom layouts
DivisionEngine.Editor.exe --cli worldtest [--ui] # world assets, save state (World window checks need --ui)
DivisionEngine.Editor.exe --cli multiworldtest [--ui] # additive worlds: scoped systems, combined rendering, persistence, play mode (World window check needs --ui)
DivisionEngine.Editor.exe --cli newprojecttest # File > New: save, default world/layout, renderer rebind
DivisionEngine.Editor.exe --cli welcometest   # startup welcome screen: banner, version, links, dismissal
DivisionEngine.Editor.exe --cli environmentdroptest # environment texture drops: material lookup, object ID picking, undo
DivisionEngine.Editor.exe --cli enabledtest [--ui] [--render] # Enabled component checks (editor chrome needs --ui, GPU draw gate needs --render)
DivisionEngine.Editor.exe --cli dsdfscenetest # DSDF scene import, instancing and exact-path rendering
DivisionEngine.Editor.exe --cli curvetest [--ui] # animation curve evaluation and serialization (inspector render needs --ui)
DivisionEngine.Editor.exe --cli minmaxtest [--ui] # [MinMaxRange] two-handle sliders for 2D vectors
DivisionEngine.Editor.exe --cli propertiestest [--ui] # Properties field editors: slider/number sync, range clamping, label wrapping
DivisionEngine.Editor.exe --cli animationtest [--ui] # animation timeline model, keying, preview, playback (window UI needs --ui)
DivisionEngine.Editor.exe --cli posttest [--ui] # lens distortion, chromatic aberration and colour curves; known-red/opt-in until fixed
DivisionEngine.Editor.exe --cli custompost    # custom post-process effects end to end
DivisionEngine.Editor.exe --cli bench         # timings
DivisionEngine.Editor.exe --cli compare       # diff against a reference
# Terrain (unit checks, CPU/GPU bake parity, streaming, refraction regression, capture):
DivisionEngine.Editor.exe --cli terrain unit
DivisionEngine.Editor.exe --cli terrain gputest
DivisionEngine.Editor.exe --cli terrain stream
DivisionEngine.Editor.exe --cli terrain glass
DivisionEngine.Editor.exe --cli terrain shot --textures procedural
```

If you change anything in `DivisionEngine.Core/Rendering`, run the matching scene before
and after and say so in the PR. A change that looks correct and shifts every pixel is not
correct.

## Run what your change touches

Do not run every command for every change. Use the gate for the files you touched, and run
the full CI list before a PR. The terrain split is in place: `terrain unit` is CPU-only and its GPU metadata probe lives in `terrain gputest`.

- **Terrain changes:** `terrain unit`, `terrain gputest`, `terrain stream` (23 checks,
  ~10-20 s warm). `gputest` and `stream` need a clear GPU (no editor, capture sweep or perf
  matrix); if the GPU is busy, run `terrain unit` alone (16 checks, ~2-3 s) and defer the
  other two. `terrain glass` and `terrain shot` are not part of the gate.
- **General changes:** `selftest`, `nodetest`, `curvetest`, `worldtest`, `terrain unit`
  (88 checks, ~18 s, GPU-free). Add the matching area command below.
- **Before a PR / cross-cutting changes:** the full GPU-free CI list, 13 commands and
  ~288 checks (~82 s).

Deep and opt-in tests run only when the change or the user asks for them: rendering-effect
suites (`aotest`, `ctsstest`, `smaatest`, `taaatest`, `denoisetest`, `shadowtest`,
`arealighttest`, `posttest`, `custompost`, `primitivetest`, `dsdfscenetest`), `geometrytest`,
full `repetitiontest`, `fluidtest`, `oceanfluidtest` (`--pipeline` adds 3 checks),
`ocean-spectrum`, `compute selftest`/`compute compile`, `multiworldtest`,
`enabledtest --render`, `newprojecttest` and every `--ui` editor-window check. UI and
capture suites are never part of a default gate.

Capture budget: for terrain iteration capture **3 representative views** (one aerial, one
mid, one close); reserve the full 8-view matrix for milestones or visual sign-off. Perf
matrices need a clean GPU and are separate from correctness captures. `terrain shot` is
evidence, not a gate: it has no assertions and exits 0 after saving; compare captures with
`--cli compare` or by review.

`posttest --ui` is known-red (three chronic failures: colour-curve strength, lens
distortion, chromatic aberration) and stays opt-in until fixed; do not put it in a gate.

Per-area map (condensed; full detail in `artifacts/terrain-research/test-audit.md`):

| Touched | Run by default | Deep/opt-in |
| --- | --- | --- |
| Terrain math/curves/sampling/bake/streaming (`Rendering/Terrain/*`, `TerrainSystem.cs`, `SDFTerrain*.cs`) | `terrain unit`, `terrain gputest`, `terrain stream` | `terrain glass`, `terrain shot`, `multiworldtest` |
| Terrain material/grass/shader binding | `terrain unit`, `terrain gputest`, `terrain stream` | `environmentdroptest`, `terrain glass`, `terrain shot`, `bench` |
| Terrain/world serialization | `terrain unit`, `worldtest`, `selftest`, `curvetest` | `terrain shot` |
| Core world/undo/CLI/node graph/curves | `selftest`, `nodetest`, `curvetest`, `worldtest`, `terrain unit` | `geometrytest` if DSDF; rendering suites if shader |
| DSDF/repetition/primitives | `nodetest`, `repetitiontest --cpu-only` | `geometrytest`, `dsdfscenetest`, full `repetitiontest`, `primitivetest` |
| Assets/scripts | `assettest` / `scripttest` | `scripttest --project`, `recompile`/`diagnostics` |
| Editor UI/fields | `windowtest`, `minmaxtest`, `propertiestest`, `animationtest`, `curvetest`, `worldtest`, `welcometest` | all `--ui` variants, `multiworldtest --ui`, `enabledtest --ui` |
| Rendering effects/post/ocean/fluid/compute | the matching one command | effect suites, `oceanfluidtest`, `fluidtest`, `ocean-spectrum`, `compute selftest`, captures |

## Continuous integration

`.github/workflows/ci.yml` runs on pull requests, pushes to `master`, and manual
dispatches. It builds the solution in `Release` on `windows-latest` with the .NET 10 SDK,
then runs two loops of GPU-free headless checks (13 commands, ~288 checks). The first is
`selftest`, `nodetest`, `assettest`, `curvetest`, and `windowtest`; the second is `worldtest`,
`terrain unit`, `animationtest`, `minmaxtest`, `propertiestest`, `environmentdroptest`,
`scripttest`, and `welcometest`. `terrain unit` is CPU-only because its GPU metadata probe
lives in `terrain gputest`, which needs hardware and is not part of CI.
The commands run in headless mode: optional `--ui` editor-window checks for `worldtest`,
`animationtest`, `minmaxtest`, `propertiestest` and `curvetest` are skipped and reported
in each command's JSON `skipped` count; they are not part of CI. The rendering scenes
(`taatest`, `aotest`, `ctsstest`, `smaatest`, `denoisetest`, `arealighttest`, `shadowtest`
and the other capture commands, plus `terrain gputest`, `terrain stream` and `terrain glass`)
are not part of CI: they need a hardware D3D12 GPU, and shader compilation alone can take
minutes on a hosted runner. The migrated engine
requires `NorthRoc.DivisionCompute` 1.0.0 (or the sibling project reference); the older 0.9.0
and 0.5.1 packages are not API-compatible with the current sources. Hosted CI has no sibling
checkout, so it forces the packaged 1.0.0 fallback (`-p:UsePackagedDivisionCompute=true` on
restore and build), which keeps the cloud samplers' manual trilinear path; async colour
readback and ocean-fluid atomics behave the same as in the sibling build.

Run the same gate locally from the repository root:

```powershell
dotnet build DivisionEngine.sln --configuration Release
$cli = 'DivisionEngine\bin\Release\net10.0\DivisionEngine.Editor.exe'
$checks = @(
    @('selftest'), @('nodetest'), @('assettest'), @('curvetest'), @('windowtest'),
    @('worldtest'), @('terrain', 'unit'), @('animationtest'), @('minmaxtest'),
    @('propertiestest'), @('environmentdroptest'), @('scripttest'), @('welcometest')
)
foreach ($command in $checks) {
    $label = $command -join ' '
    $process = Start-Process -FilePath $cli -ArgumentList (@('--cli') + $command) -Wait -NoNewWindow -PassThru
    if ($process.ExitCode -ne 0) { throw "$label failed (exit $($process.ExitCode))" }
}
```

The editor is a WinExe, so `Start-Process -Wait` is deliberate: invoking it directly from
PowerShell can return before the check finishes and lose its exit code.

## SDF complexity gate (manual, RTX 3060)

Hosted `windows-latest` CI has no D3D12 GPU, so it cannot run the rendering benchmarks.
The SDF complexity gate is a manual / self-hosted check on the RTX 3060 machine. It guards
the 3 -> 33 -> 103 object sweep: it fails when `--cli bench` regresses, or when the scene
silently stops growing.

Build Release, close any running editor window, then run from the repository root:

```powershell
dotnet build DivisionEngine.sln --configuration Release
powershell -NoProfile -ExecutionPolicy Bypass -File ci\run-complexity-gate.ps1
# pwsh (PowerShell 7) works too: pwsh ci\run-complexity-gate.ps1
```

The script refuses to start while a `DivisionEngine.Editor` process is running (exit 2),
takes the shared GPU lock directory `artifacts/sdf-performance-research/next0/.gpu-lock`
for the whole run (waiting up to 20 minutes), and always releases it. It warms up with a
short N=0 bench, then runs
`--cli bench --width 1280 --height 720 --frames 60 --warmup 10 --extra-objects N` for
N=0, 30 and 100 with 3 repeats each, using the median-of-3 avgMs.

It parses the one-line bench JSON and asserts `extraObjects == N` and
`sdfObjectCount == 3 + N` (read from the prepared frame, not inferred), plus the GPU
name, build/source timestamps, finite numbers and fps consistency. Median avgMs and
T(100)/T(0) are compared with `ci/perf-baselines/rtx3060-next1.json` (calibrated
thresholds: N=0 <= 24 ms, N=30 <= 26 ms, N=100 <= 31 ms, T100/T0 <= 1.6; the
earlier calibration is kept at `ci/perf-baselines/rtx3060.json`). It prints every raw value
and the exact commands, captures nvidia-smi GPU name/clocks/power before, after warm-up
and after the sweep, and writes raw stdout/stderr, gate.log and summary.json under
`artifacts/perf-gate/<label-timestamp>/` (override with `-OutDir`). It exits non-zero on
failure and retries the sweep once only when a threshold fails with host-load evidence
(p95 anomaly, busy GPU/CPU, low SM clock).

To capture the same N scene for an image comparison, use
`--cli shot --fixed-frame 8 --width 1280 --height 720 --extra-objects N`; it adds the same
deterministic sphere cloud as `bench` and reports `sdfObjects` / `extraObjects` in the
shot line. The baseline file holds the machine, scene, calibration measurements
(avg/median/p95 per N), tolerances and thresholds; change thresholds only with new idle
calibration runs. `-AllowStaleBuild` skips the source-newer-than-exe refusal.

An optional self-hosted job (`perf-complexity`) in `.github/workflows/ci.yml` is
workflow_dispatch-only and guarded by `vars.RUN_PERF_GATE == 'true'`; it targets
`[self-hosted, windows, rtx-3060]`. **No such runner exists yet**, so the gate is manual
for now; hosted CI keeps running only the GPU-free build and headless checks.

## Shader passes

The exact SDF renderer (`DivisionEngine.Core/Rendering/SDFShader3D.cs`) is one `[Shader]`
struct with six kernels. The kernel split is what keeps compile time sane: DXC cost grows
with the inlined size of a kernel's call graph, and the compiler only pays for what that
kernel can reach. The six kernels compile in parallel.

| Kernel | Owns | Reads | Writes |
| --- | --- | --- | --- |
| `Execute` | primary ray: march, material, direct light, AO, sky; the 2x2 grid on CTSS edge pixels | world, objects, lights, textures, terrain, `edgeMaskRead` | `outputTexture`, `depthNormals`, `materialBuffer`, `entityIdBuffer`, `primaryPosition` |
| `ExecuteReflection` | reflection bounces off the primary hit (stochastic, denoised) | the G-buffer the primary wrote | `reflectionTexture` |
| `ExecuteRefraction` | transmission through glass to the surface behind it | the G-buffer the primary wrote | `refractionTexture` |
| `ExecuteEdge` | CTSS: cone-traces each pixel and reconstructs the sub-pixel silhouette crossing it | world, objects | `edgeMaskWrite` (coverage, screen-space edge direction, depth) |
| `ExecuteSer` | CTSS: sub-pixel edge reconstruction (internal edges) | the G-buffer the primary wrote, world, objects, lights | `outputTexture` |
| `ExecuteDebug` | debug views 1-9, 11-15, 17-23 and 33-36 built from the G-buffer and final step counts | the G-buffer, final `primaryPosition.w`, texture metadata | `outputTexture` |

CTSS stages: `ExecuteEdge` classifies every pixel and writes a coverage plus a screen-space
edge direction; `Execute` then shades the 2x2 grid on pixels the reconstructed silhouette
crosses (coverage < 0.998) and one centre sample everywhere else; `ExecuteSer` blends a
second, crease-placed sample into fully covered pixels. CTSS is resolved by these follow-up
dispatches rather than inside `Execute` for a measured reason: under the old FXC backend
adding a second primary trace call site to `Execute` raised its compile time from ~111 s to
over 12 minutes. The separate kernels keep each graph smaller and compile in parallel; with
DXC the whole six-kernel struct compiles in about 108 s wall at O2 on the development machine
after the 2026-12 size trim (it was 360.8 s on 2026-12-28 for the terrain-rewrite shader).
`RenderPipeline.CtssSerEnabled`
(`--cli ... --no-ser`) toggles the SER stage for A/B comparisons.

The two secondary kernels rebuild the primary hit from the G-buffer
(`depthNormals` + `entityIdBuffer` + `materialBuffer` + `primaryPosition`) instead of
re-marching the scene; that is what keeps the extra dispatches cheap. They run after
`Execute` and before the denoise resolve. Bit 8 of `materialBuffer.z` records whether the
reflection kernel has a ray to trace, and `primaryPosition.w` carries the pixel's raymarch
step count for debug mode 4.

Debug view 16 (refraction path length) stays in `ExecuteRefraction`, which measures the
travel distance. The other debug views live in `ExecuteDebug`; that kernel also owns debug
mode 4's total step count now that `ExecuteRefraction` adds its steps to `primaryPosition.w`.
This keeps the debug-only shadow probe, BRDF path and terrain sampling out of the trace
kernels' compile graphs.

AO is split by source of occlusion: the inter-object term scans for the
second-closest object distance, while the self term probes only the hit object's field. The
self estimator is picked by `EngineSettings.SelfAmbientOcclusionMode`, or
`--self-ao off|sdf|raymarch` for captures; the material's AO strength, range and falloff
drive both terms. Terrains keep their own heightfield AO and skip the self probe.
The self hemisphere uses the object's outward SDF gradient, not the view-facing shading
normal: at a tangent silhouette the facing flip can point inward and would make the
object occlude itself.

A compute shader can bind at most eight UAVs (`D3D12_PS_CS_UAV_REGISTER_COUNT`). This
shader uses all eight; another UAV output means folding two channels together or moving a
pass.

Rules for touching this shader:

- Everything a kernel calls is inlined into it, and a helper reached by every trace kernel
  is paid for every one of them. Keep shared helpers small or out of the hot path.
- **Never dynamically index a vector component in shader code** (`v[i]`). DXC lowers it to a
  stack array (alloca) per inlined copy; the DSDF interpreter did this in
  `DsdfReadDistance`/`DsdfReadMaterial` (3,577 allocas) and that alone cost ~120 ms/frame on
  the D3D12 path even when the code never ran. Use explicit component branches instead.
- The DSDF interpreter (`DsdfField`) is kept as one `[NoInline]` function with a **scalar
  parameter ABI** (DXC rejects vector/struct parameters on `[noinline]` functions). Do not
  remove `[NoInline]` or pass structs/vectors: inlining it copies the interpreter hundreds of
  times and is what caused the alloca bloat and the 10 MB / 12-minute-PSO shader.
- Keep one trace function per pass; don't fold reflection or refraction back into the
  primary trace. That is exactly what made the shader take minutes to compile.
- Keep one primary-trace call site per kernel. A conditional second call site is not free:
  it is inlined twice, and DXC's compile cost grows with the inlined graph.
- Every mode samples the pixel centre (`BaseSampleUv`); do not reintroduce corner sampling.
- Editing any kernel recompiles every kernel of the struct (the bytecode cache key covers
  the whole HLSL), but the kernels compile in parallel.

### Shader compile workflow

Every engine shader compiles at the **Shader Optimization Level** selected in
Settings ▸ Engine Settings: **Od**, **O1**, **O2** (default), or **O3**. The **Shader Model**
dropdown targets `cs_6_0` to `cs_6_9`; the editor lists the models the current device reports
(an RTX 3060 shows through `cs_6_8`). Changing the optimization level drops the in-memory
shaders and recompiles on the next frame; changing the shader model also rebuilds the D3D12
device. The editor task list shows every kernel that is inside DXC (with the level in the
title and elapsed time in the description) followed by a task for the driver's pipeline-state
creation, so a cold compile or PSO build is never invisible. The former "Optimize SDF Shader
In Background" setting is gone: the dropdown is the single place to choose the level.

The switches below matter when measuring or isolating compile behavior:

| Switch | Effect |
| --- | --- |
| `DIVISION_SHADER_OPT_LEVEL=od\|o1\|o2\|o3` | Override the saved Shader Optimization Level for one run |
| `DIVISION_SDF_SHADER_OD=1` | Force SDFShader3D to Od regardless of the saved level |
| `DIVISION_SDF_SHADER_OPT=1` | Force SDFShader3D to O3 regardless of the saved level |
| `DIVISION_COMPUTE_SHADER_MODEL=6.0..6.9` | Override the saved Shader Model for one run |
| `DIVISION_SHADER_HLSL_OVERRIDE=SDFShader3D=<file.hlsl>` | Render a dumped HLSL instead of the translated shader (A/B a refactor) |
| `DIVISION_DISABLE_SHADER_CACHE=1` | Ignore and do not write the `.dxil` bytecode cache |
| `DIVISION_COMPUTE_PSO_WORKERS=<n\|auto>` | Concurrent PSO workers (default `auto` = half the cores, capped at six; `1` restores serial creation) |
| `DIVISION_COMPUTE_PSO_MEMORY_BUDGET_MB=<n>` | Cap for the concurrent PSO scheduler (default: measured 6,000 MB, used directly on machines with ≥15 GB RAM unless available memory is under 1 GB; smaller machines clamp it to available minus 512 MB; `0` disables concurrency) |
| `DIVISION_COMPUTE_PSO_DIAGNOSTICS=1` | Log bytecode SHA-256 for warm PSO hits too (cold JITs always log it) |
| `DIVISION_SIMULATE_DEVICE_LOSS=<frames>` | Exercise device removal and recovery after N frames |
| `DIVISION_PROFILE_FRAME=1` | Log per-frame setup/SDF/post/readback timings |
| `DIVISION_BENCH_NO_READBACK=1` | Skip the colour readback in `bench` (GPU-time diagnostic; output is not produced) |

**Edit > Clear Shader Cache and Recompile** deletes the on-disk `.dxil` bytecode (and any
leftover `.dxbc` files from older builds), drops the in-memory shaders and re-runs the cold-start path (on-demand compiles plus
the background preload). Use it when a "cold" time needs to be measured after the cache has
warmed up; `--cli compute compile --verbose --no-create` is the headless equivalent.

`--cli compute compile --verbose --no-create` measures the DXC stage only; D3D12
pipeline-state (PSO) creation is timed separately and reported as `create` when it is enabled.
It defaults to the engine Shader Optimization Level (O2); pass `--skip-opt`/`--opt0`,
`--opt1`, `--opt2`, or `--opt3` to override it, and `--shader-model cs_6_x` to target a
specific model. `--cli bench`/`shot` also accept `--shader-opt` and `--shader-model` for
per-run comparisons. The old D3D11 path had no comparable PSO stage; the benchmark report
records both costs. Note that DXCache is keyed per executable, so a warm probe does not warm
`DivisionEngine.Editor.exe`.

## Code style

- License headers are enforced by `DivisionEngine.sln.licenseheader`. New files carry it;
  don't strip it from existing ones.
- Everything is **MIT**, except `DivisionEngine.Core/Rendering/Terrain/TerrainRendering.cs`,
  which contains MPL-2.0 code derived from Rune Skovbo Johansen's erosion filter. If you
  touch that file, leave its notice intact. See `THIRD_PARTY_NOTICES.md`.
- Nullable reference types are enabled. Warnings are tolerated but new ones are not.
- Match the surrounding code. There is no formatter config to argue with.

## AI-assisted contributions

Allowed, no disclosure required - the maintainer uses an assistant too. The bar is the
same for everyone: the change must build, must be reasoned about by a human, and must come
with whatever verification the area needs (a test scene result at minimum).

What gets rejected is not "AI wrote this." It's "nobody can explain why this code is here."

## Pull requests

- **Keep them small and single-purpose.** One feature or one fix.
- **Don't reformat unrelated files.** A 200-file whitespace diff will be closed unread.
- **Say what you ran.** "Built on Windows 11, RTX 3060, `--cli ctsstest` before/after" is the
  ideal sentence.
- If it's a big change, open an issue or a discussion first so we don't both waste an evening.

## Where to ask

Open a [discussion](https://github.com/NorthRocStudios/DivisionEngine/discussions) for
questions and ideas, or an issue for something concrete and actionable.
