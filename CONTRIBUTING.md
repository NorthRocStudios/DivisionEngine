# Contributing to Division Engine

Thanks for looking. Division Engine is an alpha maintained by one person, and it is
deliberately opinionated: signed distance fields instead of meshes, shaders written in
C#, compute-driven rendering. Contributions that fit that direction are very welcome.
Contributions that fight it will probably be declined, and it's not personal.

## Before you start

- **Windows 10/11.** The renderer is Direct3D 11 only right now.
- **A D3D11-capable GPU.** Software rendering is far too slow for the raymarcher.
- **.NET 10 SDK.**
- **`fxc.exe`** from the Windows SDK. Shaders are compiled at runtime; the first build
  of the raymarch shader takes minutes, and the output is cached on disk.

## Build and run

```powershell
dotnet build DivisionEngine.sln
dotnet run --project DivisionEngine\DivisionEngine.Editor.csproj
```

The first launch can look like a hang while the shader cache warms up. It isn't.

## The test scenes are the test suite

There are a handful of unit tests in `DivisionEngine.Core/Tests` covering data and systems,
but the rendering story is the CLI. It renders fixed scenes and writes reference images plus
timing logs into `artifacts/`. Those scenes are the project's real regression tests:

```powershell
DivisionEngine.Editor.exe --cli help          # list every command
DivisionEngine.Editor.exe --cli selftest      # the broad one
DivisionEngine.Editor.exe --cli aotest        # self-ambient-occlusion (off / SDF samples / ray marched)
DivisionEngine.Editor.exe --cli ctsstest      # cone-traced supersampling
DivisionEngine.Editor.exe --cli smaatest      # subpixel morphological anti-aliasing
DivisionEngine.Editor.exe --cli taatest       # temporal anti-aliasing
DivisionEngine.Editor.exe --cli denoisetest   # reflection/refraction denoiser
DivisionEngine.Editor.exe --cli arealighttest # area light soft shadows
DivisionEngine.Editor.exe --cli shadowtest
DivisionEngine.Editor.exe --cli nodetest      # node graph evaluation
DivisionEngine.Editor.exe --cli primitivetest # SDF primitive components, including ellipsoid, hex prism and link
DivisionEngine.Editor.exe --cli geometrytest  # DSDF format + Geometry Editor (nodes, graph import/export, preview)
DivisionEngine.Editor.exe --cli windowtest    # dock layouts, built-in presets, custom layouts
DivisionEngine.Editor.exe --cli worldtest     # world assets, save state and the World window
DivisionEngine.Editor.exe --cli multiworldtest # additive worlds: scoped systems, combined rendering, persistence, play mode
DivisionEngine.Editor.exe --cli newprojecttest # File > New: save, default world/layout, renderer rebind
DivisionEngine.Editor.exe --cli welcometest   # startup welcome screen: banner, version, links, dismissal
DivisionEngine.Editor.exe --cli environmentdroptest # environment texture drops: material lookup, object ID picking, undo
DivisionEngine.Editor.exe --cli dsdfscenetest # DSDF scene import, instancing and exact-path rendering
DivisionEngine.Editor.exe --cli curvetest     # animation curve evaluation and serialization
DivisionEngine.Editor.exe --cli minmaxtest [--ui] # [MinMaxRange] two-handle sliders for 2D vectors
DivisionEngine.Editor.exe --cli animationtest # animation timeline model, keying, preview, playback and window UI
DivisionEngine.Editor.exe --cli posttest      # lens distortion, chromatic aberration and colour curves
DivisionEngine.Editor.exe --cli custompost    # custom post-process effects end to end
DivisionEngine.Editor.exe --cli bench         # timings
DivisionEngine.Editor.exe --cli compare       # diff against a reference
# Terrain (bake + streaming, textures, reference images):
DivisionEngine.Editor.exe --cli terrain unit
DivisionEngine.Editor.exe --cli terrain gputest
DivisionEngine.Editor.exe --cli terrain textures
DivisionEngine.Editor.exe --cli terrain glass
DivisionEngine.Editor.exe --cli terrain shot --textures procedural
```

If you change anything in `DivisionEngine.Core/Rendering`, run the matching scene before
and after and say so in the PR. A change that looks correct and shifts every pixel is not
correct.

## Continuous integration

`.github/workflows/ci.yml` runs on pull requests, pushes to `master`, and manual
dispatches. It builds the solution in `Release` on `windows-latest` with the .NET 10 SDK,
then runs the GPU-free headless checks: `selftest`, `nodetest`, `assettest`, `curvetest`,
and `windowtest`. The rendering scenes are not part of CI: they need a hardware D3D11
GPU, and shader compilation alone can take minutes on a hosted runner.

Run the same gate locally from the repository root:

```powershell
dotnet build DivisionEngine.sln --configuration Release
$cli = 'DivisionEngine\bin\Release\net10.0\DivisionEngine.Editor.exe'
foreach ($check in 'selftest', 'nodetest', 'assettest', 'curvetest', 'windowtest') {
    $process = Start-Process -FilePath $cli -ArgumentList '--cli', $check -Wait -NoNewWindow -PassThru
    if ($process.ExitCode -ne 0) { throw "$check failed (exit $($process.ExitCode))" }
}
```

The editor is a WinExe, so `Start-Process -Wait` is deliberate: invoking it directly from
PowerShell can return before the check finishes and lose its exit code.

## Shader passes

The exact SDF renderer (`DivisionEngine.Core/Rendering/SDFShader3D.cs`) is one `[Shader]`
struct with six kernels. The kernel split is what keeps compile time sane: fxc cost grows
superlinearly with the inlined size of a kernel's call graph, and the compiler only pays
for what that kernel can reach.

| Kernel | Owns | Reads | Writes |
| --- | --- | --- | --- |
| `Execute` | primary ray: march, material, direct light, AO, sky; the 2x2 grid on CTSS edge pixels | world, objects, lights, textures, terrain, `edgeMaskRead` | `outputTexture`, `depthNormals`, `materialBuffer`, `entityIdBuffer`, `primaryPosition` |
| `ExecuteReflection` | reflection bounces off the primary hit (stochastic, denoised) | the G-buffer the primary wrote | `reflectionTexture` |
| `ExecuteRefraction` | transmission through glass to the surface behind it | the G-buffer the primary wrote | `refractionTexture` |
| `ExecuteEdge` | CTSS: cone-traces each pixel and reconstructs the sub-pixel silhouette crossing it | world, objects | `edgeMaskWrite` (coverage, screen-space edge direction, depth) |
| `ExecuteSer` | CTSS: sub-pixel edge reconstruction (internal edges) | the G-buffer the primary wrote, world, objects, lights | `outputTexture` |
| `ExecuteDebug` | debug views 1-9, 11-15 and 17-18 built from the G-buffer and final step counts | the G-buffer, final `primaryPosition.w`, texture metadata | `outputTexture` |

CTSS stages: `ExecuteEdge` classifies every pixel and writes a coverage plus a screen-space
edge direction; `Execute` then shades the 2x2 grid on pixels the reconstructed silhouette
crosses (coverage < 0.998) and one centre sample everywhere else; `ExecuteSer` blends a
second, crease-placed sample into fully covered pixels. CTSS is resolved by these follow-up
dispatches rather than inside `Execute` for a measured reason: adding a second primary trace
call site to `Execute` raised its compile time from ~111 s to over 12 minutes, while the same
work as separate kernels compiles in parallel with it. `RenderPipeline.CtssSerEnabled`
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

A compute shader can bind at most eight UAVs (`D3D11_PS_CS_UAV_REGISTER_COUNT`). This
shader uses all eight; another UAV output means folding two channels together or moving a
pass.

Rules for touching this shader:

- Everything a kernel calls is inlined into it, and a helper reached by every trace kernel
  is paid for every one of them. Keep shared helpers small or out of the hot path.
- Keep one trace function per pass; don't fold reflection or refraction back into the
  primary trace. That is exactly what made the shader take minutes to compile.
- Keep one primary-trace call site per kernel. A conditional second call site is not free:
  it is inlined twice, and fxc's cost is superlinear in the inlined graph.
- Every mode samples the pixel centre (`BaseSampleUv`). `ForceCenteredSampling` is a
  no-op kept for existing call sites; do not reintroduce corner sampling.
- Editing any kernel recompiles every kernel of the struct (the bytecode cache key covers
  the whole HLSL), but the kernels compile in parallel.

### Shader compile workflow

The exact SDF shader is compiled twice by the renderer: a fast variant
(`SkipOptimization`) the first time a frame needs it, then a one-time optimized variant in
the background. The editor task list labels the second one **Optimizing**, because it does not
block rendering - the fast variant is already on screen while it runs. It is the expensive part
on a big edit (minutes of CPU and ~2-3 GB for D3DCompiler), so these switches matter:

| Switch | Effect |
| --- | --- |
| `DIVISION_SDF_SHADER_OD=1` | Keep the fast variant; skip the background optimized build entirely |
| `DIVISION_SDF_SHADER_OPT=1` | Compile the optimized variant directly (how its runtime worth is measured) |
| `DIVISION_SHADER_HLSL_OVERRIDE=SDFShader3D=<file.hlsl>` | Render a dumped HLSL instead of the translated shader (A/B a refactor) |
| `DIVISION_DISABLE_SHADER_CACHE=1` | Ignore and do not write the bytecode cache |

**Edit > Clear Shader Cache and Recompile** deletes the on-disk bytecode, drops the in-memory
shaders and re-runs the cold-start path (on-demand compiles plus the background preload). Use
it when a "cold" time needs to be measured after the cache has warmed up;
`tools/measure-shader-compile.ps1` is the headless equivalent.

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
