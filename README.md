<div align="left">

<img width="128" height="128" alt="DivisionEngineLogoR" src="https://github.com/user-attachments/assets/4495b5e3-012d-42e4-8e04-1eecbf22ee1d" />

# Division Engine

[![Version](https://img.shields.io/github/v/release/NorthRocStudios/DivisionEngine?label=Version&include_prereleases)](https://github.com/NorthRocStudios/DivisionEngine/releases)
[![License](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![.NET](https://img.shields.io/badge/.NET-10.0-purple)](https://dotnet.microsoft.com/)
[![Build](https://github.com/NorthRocStudios/DivisionEngine/actions/workflows/ci.yml/badge.svg?branch=master&event=push)](https://github.com/NorthRocStudios/DivisionEngine/actions/workflows/ci.yml)

<img width="2546" height="1390" alt="Screenshot 2027-01-01 235436" src="https://github.com/user-attachments/assets/2906595f-7bb3-43b6-990e-b9b258842319" />

> [NorthRoc Studios](https://northroc.org/#/about) is an AI computer graphics research studio. This project uses DeepSeek Harness for code generation and testing. Division Engine is Windows-only for now.

Picture this:
- **No Polygons.** Worlds are signed distance fields, built with geometry nodes allowing for infinite detail and special geometrical effects.
- **Shaders In C#.** DivisionCompute translates C# structs to HLSL at runtime; the CPU and GPU both use [DivisionMath](https://github.com/NorthRocStudios/DivisionMath).
- **Data-Oriented Designed.** The engine is completely ECS-based, meaning entity data is efficient to access and write to.
- **Editor Tooling.** Using Avalonia UI, the Division Editor is designed from the ground up for this engine, with UX a key design principle.

Division Engine cuts no corners - literally. Every model is an analytic signed distance field: no polygons, no voxelization, no grids, no volumes.

</div>

## What Are SDFs?

*Signed Distance Fields* are spatial fields represented by a mathematical function, in 2D or 3D. Usually, the convention of using negative values inside the object and positive values outside the object is applied. SDFs are important in computer graphics and related fields. Often, they are used for collision detection in cloth animation, soft-body physics effects, malleable geometry, volumetric effects, and fluid simulation. In this engine however, SDFs are used for all rendering, allowing for special operations like blending objects and deformations that were previously challenging or impossible in traditional triangle-based engines.
(https://developer.nvidia.com/gpugems/gpugems3/part-v-physics-simulation/chapter-34-signed-distance-fields-using-single-pass-gpu)

## How to Work with ECS

*ECS* or an entity-component-system framework is a way of organizing game data such that it is memory efficient and hyper-performant. Entities are simply IDs with components stored as a dictionary in an "ECS World" object. Systems are code files written that operate on an awake --> update --> fixed update --> render schedule, allowing components to be manipulated during different engine loops/stages. For more information on ECS, check out how the Unity game engine implemented its ECS framework here: https://unity.com/ecs

## Framework

Division Engine is built on four core packages: Silk.NET, DivisionCompute, DivisionMath, and AvaloniaUI.
Check them out here:
- [Silk.NET](https://github.com/dotnet/Silk.NET)
- [DivisionCompute](https://github.com/NorthRocStudios/DivisionCompute) - C# to HLSL source-to-source compiler and Direct3D 12 (DXC/DXIL) compute runtime
- [DivisionMath](https://github.com/NorthRocStudios/DivisionMath) - vectorized math library built for near 1:1 parity with HLSL
- [AvaloniaUI](https://github.com/AvaloniaUI/Avalonia)

## Resources

Follow the development: https://trello.com/b/mWtyHBMf/division-engine

Tutorials by Inigo Quilez (Not sponsored, just useful for learning constructive geometry):
- Build mathematical worlds: https://youtu.be/0ifChJ0nJfM?si=ypKU1rz-8JloPlj2
- Build a 3D landscape: https://youtu.be/BFld4EBO2RE?si=EASXvq-ez2qBOIHN
- Paint a 3D character with math: https://youtu.be/8--5LwHRhjk?si=fH9QwvCz6dLptHE1

## Editor Preview Screenshots

Realtime Cloud System:
<img width="1919" height="1028" alt="Screenshot 2026-12-23 232407" src="https://github.com/user-attachments/assets/5df55f69-ff5f-4f0e-a161-fa9c3725006e" />

Geometry Node Editor:
<img width="1919" height="1028" alt="Screenshot 2026-12-08 110801" src="https://github.com/user-attachments/assets/236c8149-de7b-4dc3-89c6-ed6546f7be91" />

Low Light:
<img width="1919" height="1031" alt="Screenshot 2026-12-02 181432" src="https://github.com/user-attachments/assets/a5ea4df5-541f-4807-89d7-3289b0e57a55" />

Terrain System:
<img width="1919" height="1025" alt="Screenshot 2026-11-17 161534" src="https://github.com/user-attachments/assets/6bbb4b10-40a6-4cde-9a2f-d2a73cce3108" />

Completely Customizable Editor Layouts:
<img width="1919" height="1031" alt="Screenshot 2026-12-03 002028" src="https://github.com/user-attachments/assets/3bff23e1-0c65-4ed8-b122-2557db1d0372" />

## Documentation

Feature documentation and API guides are in the [Division Engine wiki](https://github.com/NorthRocStudios/DivisionEngine/wiki):

- **Getting started:** [Editor Overview](https://github.com/NorthRocStudios/DivisionEngine/wiki/Editor-Overview), [Projects and Assets](https://github.com/NorthRocStudios/DivisionEngine/wiki/Projects-and-Assets), [ECS and Components](https://github.com/NorthRocStudios/DivisionEngine/wiki/ECS-and-Components), [Scripting](https://github.com/NorthRocStudios/DivisionEngine/wiki/Scripting), [Division CLI](https://github.com/NorthRocStudios/DivisionEngine/wiki/Division-CLI)
- **Scene:** [SDF Modeling](https://github.com/NorthRocStudios/DivisionEngine/wiki/SDF-Modeling), [Materials and Textures](https://github.com/NorthRocStudios/DivisionEngine/wiki/Materials-and-Textures), [Animation Curves](https://github.com/NorthRocStudios/DivisionEngine/wiki/Animation-Curves), [Lighting and Environment](https://github.com/NorthRocStudios/DivisionEngine/wiki/Lighting-and-Environment), [Cameras and Post Processing](https://github.com/NorthRocStudios/DivisionEngine/wiki/Cameras-and-Post-Processing), [Area Lights](https://github.com/NorthRocStudios/DivisionEngine/wiki/Area-Lights), [Terrain System](https://github.com/NorthRocStudios/DivisionEngine/wiki/Terrain-System)
- **Rendering:** [Rendering Pipeline](https://github.com/NorthRocStudios/DivisionEngine/wiki/Rendering-Pipeline), [Cone-Traced Supersampling](https://github.com/NorthRocStudios/DivisionEngine/wiki/Cone-Traced-Supersampling), [Reflection and Refraction Denoising](https://github.com/NorthRocStudios/DivisionEngine/wiki/Reflection-and-Refraction-Denoising), [Custom Post-Process Effects](https://github.com/NorthRocStudios/DivisionEngine/wiki/Custom-Post-Process-Effects), [Realtime Cached Reflections](https://github.com/NorthRocStudios/DivisionEngine/wiki/Realtime-Cached-Reflections) (design note)
- **Editor tools:** [Node Editor](https://github.com/NorthRocStudios/DivisionEngine/wiki/Node-Editor), [Geometry Editor](https://github.com/NorthRocStudios/DivisionEngine/wiki/Geometry-Editor), [Dockable Editor Windows](https://github.com/NorthRocStudios/DivisionEngine/wiki/Dockable-Editor-Windows), [Editor Layouts](https://github.com/NorthRocStudios/DivisionEngine/wiki/Editor-Layouts), [Editor Styles](https://github.com/NorthRocStudios/DivisionEngine/wiki/Editor-Styles)
- **API:** [DivisionMath and DivisionCompute](https://github.com/NorthRocStudios/DivisionEngine/wiki/DivisionMath-and-DivisionCompute), [API Overview](https://github.com/NorthRocStudios/DivisionEngine/wiki/API-Overview), [ECS API](https://github.com/NorthRocStudios/DivisionEngine/wiki/ECS-API), [Components API](https://github.com/NorthRocStudios/DivisionEngine/wiki/Components-API), [Rendering API](https://github.com/NorthRocStudios/DivisionEngine/wiki/Rendering-API), [Node Graph API](https://github.com/NorthRocStudios/DivisionEngine/wiki/Node-Graph-API), [Projects and Scripting API](https://github.com/NorthRocStudios/DivisionEngine/wiki/Projects-and-Scripting-API), [Runtime Services API](https://github.com/NorthRocStudios/DivisionEngine/wiki/Runtime-Services-API)

> **A note on ComputeSharp:** earlier previews of Division Engine built shaders with [ComputeSharp](https://github.com/Sergio0694/ComputeSharp). The engine has since migrated to DivisionCompute and DivisionMath: shader translation, bytecode compilation, resource binding, and dispatch all live in DivisionCompute, and no engine project references ComputeSharp anymore. The current DivisionCompute 1.0.0 backend targets Direct3D 12 with DXC-compiled DXIL (cached on disk between runs) and shares one math API between CPU and GPU code.

## AI Disclaimer

This project uses DeepSeek Harness for code generation and testing. The wiki is also maintained by an agent as of now. All of these are subject to change when the engine becomes more stable, when I get closer towards pushing release candidates. Documentation will be rewritten, but as the API is changing so quickly now there is no incentive to spend extra time tuning the docs. This README is not AI generated and any promotional content, or content I post online related to Division Engine is also not AI generated.

## License

Division Engine is free and open-source software licensed under the **MIT License**. You can use it commercially, modify it, and redistribute it - including inside closed-source games and tools - with no obligation to publish your own code. Keep the copyright notice, and please don't use the NorthRoc Studios or Division Engine names to promote a fork.

See [LICENSE](LICENSE) for the full terms and [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) for bundled third-party components and the exact scope of each license; where this summary and the notices differ, the notices control. In particular, the terrain erosion filter in `TerrainRendering.cs` retains MPL-2.0 code from Rune Skovbo Johansen, and the retained Seascape look-calibration constants and value-noise helpers in `OceanSeascapeShader.cs` and `OceanFluidRenderShader.cs` remain under CC BY-NC-SA 3.0 (attribution, non-commercial, share-alike). Those portions are not relicensed by MIT; the rest of the project's own code is MIT.
