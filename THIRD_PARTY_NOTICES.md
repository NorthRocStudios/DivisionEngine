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
- **License:** Mozilla Public License, v. 2.0 — <https://mozilla.org/MPL/2.0/>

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

### Ms2SD1 "Seascape" wave field

- **Files:** `DivisionEngine.Core/Rendering/Ocean/OceanSeascapeShader.cs`
- **Author:** Alexander Alekseev (TDM)
- **Source:** <https://www.shadertoy.com/view/Ms2SD1> ("Seascape", 2014)
- **License:** Creative Commons Attribution-NonCommercial-ShareAlike 3.0
  Unported — <https://creativecommons.org/licenses/by-nc-sa/3.0/>

The Seascape octave ladder, sea-octave shaping and look model are adapted from the
original Shadertoy at the project owner's request. This portion remains under
CC BY-NC-SA 3.0 (attribution, non-commercial, share-alike) and is not relicensed by
this project; the MIT license of the rest of Division Engine does not override it.
The dispersive residual layer references the method of Stefan Jeschke and Chris
Wojtan, *Generalizing Shallow Water Simulations with Dispersive Surface Waves*,
ACM TOG 42(4), Article 83 (2023), DOI 10.1145/3592098; no paper code was available
or copied.

## Runtime dependencies

| Component | Version | License |
|---|---|---|
| [Avalonia UI](https://avaloniaui.net/) | 12.1.x | MIT |
| [Silk.NET](https://github.com/dotnet/Silk.NET) | 2.23.0 | MIT |
| [SkiaSharp](https://github.com/mono/SkiaSharp) (wraps Skia, BSD-3-Clause) | 4.155.0 | MIT |
| [CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet) | 8.4.2 | MIT |
| [ReactiveUI.Avalonia](https://github.com/reactiveui/ReactiveUI) | 12.1.6 | MIT |
| [Material.Icons.Avalonia](https://github.com/SKProCH/Material.Icons) | 3.0.2 | MIT |
| [Microsoft.CodeAnalysis.CSharp (Roslyn)](https://github.com/dotnet/roslyn) | 5.9.0 | MIT |
| [NVorbis](https://github.com/ioctlLR/NVorbis) | 0.10.5 | MIT |
| [System.Management](https://github.com/dotnet/runtime) | 11.0.0 | MIT |
| [Avalonia.Fonts.Inter](https://github.com/rsms/inter) (Inter typeface) | 12.1.6 | SIL Open Font License 1.1 |
| .NET runtime and SDK | 10.0 | MIT |
| [Vortice.Direct3D12](https://github.com/amerkoleci/Vortice.Windows) (via DivisionCompute) | 3.8.3 | MIT |
| [Vortice.Dxc](https://github.com/amerkoleci/Vortice.Windows) (via DivisionCompute) | 3.8.3 | MIT |
| [Vortice.Dxc.Native](https://github.com/amerkoleci/Vortice.Windows) (bundles Microsoft DirectX Shader Compiler 1.9.2602.17) | 1.0.5 | Microsoft DirectX Shader Compiler license (`LICENSE-MS.txt` in the package) |

## First-party packages

`NorthRoc.DivisionCompute` and `NorthRoc.DivisionMath` are published by
NorthRoc Studios from separate repositories and are licensed there.
