# Third-Party Notices

Division Engine is licensed under the MIT License (see `LICENSE`). It
includes or depends on the following third-party components, each governed by
its own license. This file lists direct dependencies; transitive dependencies
carry their own licenses as well.

## Code included in this repository

### Phacelle Noise and Terrain Erosion Filter

- **Files:** `DivisionEngine.Core/Rendering/Terrain/TerrainRendering.cs`
  (the Phacelle noise and `ErosionFilter` portions)
- **Author:** Rune Skovbo Johansen
- **Source:** <https://www.shadertoy.com/view/wXcfWn> ("Advanced Terrain Erosion Filter")
- **License:** Mozilla Public License, v. 2.0 (<https://mozilla.org/MPL/2.0/>)

These portions remain under MPL-2.0 and are not relicensed by this project. The
remainder of that file, and the rest of Division Engine, is MIT. The original
technique derives from Clay John (<https://www.shadertoy.com/view/MtGcWh>) and
Fewes (<https://www.shadertoy.com/view/7ljcRW>).

### SMAA (Subpixel Morphological Antialiasing)

- **Files:** `DivisionEngine.Core/Rendering/AntiAliasing/SMAA*.cs`
- **Authors:** Jorge Jimenez, Jose I. Echevarria, Belen Masia, Fernando Navarro
  and Diego Gutierrez
- **Source:** <https://github.com/iryoku/smaa> (paper:
  <http://www.iryoku.com/smaa/>)
- **License:** MIT

The SMAA shader passes and the area/search lookup-table generators are ports of
the reference implementation and its `Scripts/AreaTex.py` / `Scripts/SearchTex.py`
generators. The translation to DivisionCompute keeps the reference's algorithm
and precomputed tables; the comment headers in those files identify the ported
pieces.

Copyright &copy; 2013 Jorge Jimenez (jorge@iryoku.com), Jose I. Echevarria
(joseignacioechevarria@gmail.com), Belen Masia (bmasia@unizar.es), Fernando
Navarro (fernandn@microsoft.com), Diego Gutierrez (diegog@unizar.es).

Permission is hereby granted, free of charge, to any person obtaining a copy of
this software and associated documentation files (the "Software"), to deal in
the Software without restriction, including without limitation the rights to
use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of
the Software, and to permit persons to whom the Software is furnished to do so,
subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software. As clarification, there is no
requirement that the copyright notice and permission be included in binary
distributions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS
FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR
COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER
IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN
CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.

### Hillaire 2020 sky/atmosphere reference

- **Files:** `DivisionEngine.Core/Rendering/Atmosphere/AtmosphereLutsShader.cs`,
  `DivisionEngine.Core/Rendering/Atmosphere/SkyDetailShader.cs`
- **Paper:** Sébastien Hillaire, *A Scalable and Production Ready Sky and Atmosphere
  Rendering Technique*, EGSR 2020, Computer Graphics Forum 39(4).
  <https://doi.org/10.1111/cgf.14050>
- **Reference implementation:** <https://github.com/sebh/UnrealEngineSkyAtmosphere>
  (MIT licence).
- **License:** MIT.

The transmittance/multiple-scattering/sky-view LUT parameterisations, the
multiple-scattering approximation, sky-view integration, and aerial-perspective
composition follow the paper and its MIT-licensed reference implementation. The
C#/DivisionCompute translation and equirectangular sky adaptation are Division Engine
code. The HZD/Nubis cloud-shaping formula was reimplemented from the published
papers; no source was copied from the CC BY-NC-SA 4.0 `MdGfzh` (Himalayas) or
CC BY-NC-SA 3.0 `XslGRr` Shadertoys.

### Ms2SD1 "Seascape" look calibration and value-noise helpers (retained)

- **Files:** `DivisionEngine.Core/Rendering/Ocean/OceanSeascapeShader.cs`,
  `DivisionEngine.Core/Rendering/Ocean/OceanFluidRenderShader.cs`
- **Author:** Alexander Alekseev (TDM)
- **Source:** <https://www.shadertoy.com/view/Ms2SD1> ("Seascape", 2014)
- **License:** Creative Commons Attribution-NonCommercial-ShareAlike 3.0
  Unported (<https://creativecommons.org/licenses/by-nc-sa/3.0/>)

The Seascape octave wave field, the derived surface field, the dispersive Airy/eWave
residual layer and the foam-advection copies have been removed from Division Engine; the
live ocean wave field is the original spectral FFT cascades. The retained portions adapted
from the original Shadertoy at the project owner's request are the shading/look
calibration constants (the grazing Fresnel cap, the deep/sea-base/crest/foam colours, the
wrap/crest tint, and the crest-tint reference amplitude) and the
value-noise helpers used for the foam breakup/coverage noise, mirrored in the Ocean Fluid
liquid shading. Those retained portions remain under CC BY-NC-SA 3.0 (attribution,
non-commercial, share-alike) and are not relicensed by this project; the MIT license of
the rest of Division Engine does not override it.

### Crest Ocean System (reference source, adapted shading formulas)

- **Files:** `DivisionEngine.Core/Rendering/Ocean/OceanSeascapeShader.cs` (2D height-field wave
  shadow scatter-colour/SSS response), reference snapshot under `artifacts/crest-reference/`
- **Author:** Wave Harmonic and contributors
- **Source:** <https://github.com/wave-harmonic/crest> (snapshot commit `f8cd841a9c83ae208d30160645f6ce73bc1d09f0`)
- **License:** MIT (Copyright (c) 2019 Wave Harmonic and contributors)

The ocean subsurface-scattering response follows Crest's `OceanEmission.hlsl` `ScatterColour`
(additive `(base + sun*towardsSun)*sssTint*lightCol` subsurface term masked by the FFT Jacobian).
The 2D height-field shadow march and its Crest-style scatter-colour shadow/Beer-Lambert transmission
coupling (handoff 06) were **removed on 2026-12-29 at the user's direction**; trough/lee AO is the
only wave self-shading and cloud shadow comes from the engine's own cloud shadow map. All
DivisionCompute translations are Division Engine code. The full Crest shader snapshot saved under
`artifacts/crest-reference/` is untracked working reference material, not a runtime dependency.

The foam shading and foam source work (handoff 07) also follows Crest's MIT shader formulas:
`OceanFoam.hlsl` — the black-point feather `smoothstep(1 - foam, 1 - foam + _WaveFoamFeather, texture)`
(used here as a hole/ragged-edge mask over our procedural erosion field), the 3D foam normal from a
finite-differenced thresholded foam field `normalize(n + strength * (-dfdx, 0, -dfdz))` with
`_WaveFoamNormalStrength` 3.5, sun Lambert + ambient + a tight wet specular lobe
`pow(reflect(-view, fN) · lightDir, 293) * 0.15 * lightCol` (widened to 220 / 0.30 for our coarser
procedural footprint), `_WaveFoamLightScale` 1.35 and the demo material's foam alpha 0.686; and
`UpdateFoam.compute` — the unresolved-wave variance `foamBase` term in the whitecap source (here
derived from our existing per-cascade slope-variance uniforms, not from Crest's AnimatedWaves.w).
The unified persistent foam history (`OceanFoamStateShader.cs`, 2026-12-29) additionally follows
`UpdateFoam.compute`'s structure: a world-anchored previous-state field advected by a drift
velocity, fade `foam *= max(0, 1 - _FoamFadeRate * dt)` with `_FoamFadeRate = 0.8`, the 30 Hz update
(High 2048^2 / 512 m, Medium 512^2 / 256 m, Low 256^2 / 128 m), and crest injection at
`5 * dt * strength * source`. Our source is the crest-specific all-band model from the surface path
(per-band local height peaks, combined big-crest fold/crest/steepness, c3-c5 micro slopes and
unresolved slope variance), not Crest's combined displacement Jacobian; `foamBase` is a calibrated
normalised slope-variance term (not AnimatedWaves.w). Advection is wind drift only (no Crest flow
map), the shoreline deposit remains the separate surface band, and the foam lace is Division
Engine's own procedural Worley octaves plus erosion, bubble and froth layers, each scrolling at its
own cell-proportional speed (no Crest texture or asset is used).
The Worley/Voronoi lace and fine octaves, patch/streak coverage, missing-wave mapping, foam
composition, shoreline shoaling, surf break criterion, swash/run-up, wet sand and shore band are
Division Engine code (Crest has no shoaling/run-up; its shore foam is a sim deposit). No Crest
textures, materials or presets are used.

## Runtime dependencies

| Component | Version | License |
|---|---|---|
| [Avalonia UI](https://avaloniaui.net/) | 12.2.2 | MIT |
| [Avalonia.Controls.DataGrid](https://avaloniaui.net/) | 12.1.2 | MIT |
| [Silk.NET](https://github.com/dotnet/Silk.NET) | 2.23.0 | MIT |
| [Silk.NET.OpenAL](https://github.com/dotnet/Silk.NET) | 2.23.0 | MIT |
| [SkiaSharp](https://github.com/mono/SkiaSharp) (wraps Skia, BSD-3-Clause) | 4.159.0 | MIT |
| [CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet) | 8.4.2 | MIT |
| [ReactiveUI.Avalonia](https://github.com/reactiveui/ReactiveUI) | 12.1.9 | MIT |
| [Material.Icons.Avalonia](https://github.com/SKProCH/Material.Icons) | 3.0.2 | MIT |
| [Microsoft.CodeAnalysis.CSharp (Roslyn)](https://github.com/dotnet/roslyn) | 5.13.0 | MIT |
| [NVorbis](https://github.com/ioctlLR/NVorbis) | 0.10.5 | MIT |
| [System.Management](https://github.com/dotnet/runtime) | 11.0.1 | MIT |
| [Avalonia.Fonts.Inter](https://github.com/rsms/inter) (Inter typeface) | 12.2.2 | SIL Open Font License 1.1 |
| .NET runtime and SDK | 10.0 | MIT |
| [Vortice.Direct3D12](https://github.com/amerkoleci/Vortice.Windows) (via DivisionCompute) | 3.8.3 | MIT |
| [Vortice.Dxc](https://github.com/amerkoleci/Vortice.Windows) (via DivisionCompute) | 3.8.3 | MIT |
| [Vortice.Dxc.Native](https://github.com/amerkoleci/Vortice.Windows) (bundles Microsoft DirectX Shader Compiler 1.9.2602.17) | 1.0.5 | Microsoft DirectX Shader Compiler license (`LICENSE-MS.txt` in the package) |

## First-party packages

`NorthRoc.DivisionCompute` 1.0.0 and `NorthRoc.DivisionMath` 0.3.2 are published by
NorthRoc Studios from separate repositories and are licensed there.
