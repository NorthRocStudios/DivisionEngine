# Geometry Editor

The Geometry Editor is the Division Engine node editor for building signed-distance
shapes. It is a normal dockable editor window (View -> **Geometry Editor**) built on the
shared node-editor toolkit, so it inherits tab dragging, floating windows, layouts, undo,
multi-select, the add-node search panel and the inspector.

The editor is the first consumer of the Shape Editor / **DSDF** format work. A graph can
be built by hand, imported from a `.dsdf` file, edited, and exported back to a portable
asset. The window is intentionally called **Geometry Editor**: it is the geometry-nodes
workspace, not a generic node graph and not the future Material/Audio/Animation editors.

## Opening it

- **View -> Geometry Editor**, or the **+** button on any tab group and pick it.
- The window title and tab are `Geometry Editor`.
- A starter graph (a box with a control driving its corner rounding, a material and an
  output) is created so the window is immediately editable.
- **View -> Examples -> Node Editor (Example)** opens the base node editor, which contains
  only the shared value, math and input nodes and no geometry operators.

## Node scope

Geometry operators (plus the Geometry Output and Control nodes) are listed **only** in
the Geometry Editor's add-node search. Value, math and input nodes are shared by every
node editor. The old SDF primitive/operator nodes and the SDF Playground window have been
removed; the Geometry Editor's geometry nodes replace them.

## The window

| Area | What it does |
| --- | --- |
| Toolbar | Open/save the native node-graph JSON, **import/export `.dsdf`**, undo/redo, add node, frame, zoom, evaluate, and one button that toggles the side panel (shape preview + inspector). |
| Canvas | The shared node canvas: drag nodes, wire ports, marquee select, right-click context menu, Space opens the grouped node search. All node titles, port labels and value fields scale together with zoom, and the zoom range goes down to **5%** for large-graph overviews. |
| Shape preview | DivisionCompute-rendered preview of the graph's `Geometry Output` (CPU fallback). Drag to orbit, wheel to zoom, the frame button resets the camera. |
| Inspector | Selected node parameters, reflected properties and ports in aligned label/value rows. Node names are fixed; a geometry output's node preview image is full-bleed to the node edges. |

The native graph document (`.nodegraph.json`) is the working document: it keeps node
positions, numeric nodes and undo history. `.dsdf` is the interchange/asset format. See
[DSDF integration](#dsdf-integration) for exactly what is preserved.

## Node library

Geometry operators are still exported as DSDF v0.1 opcodes, but a few editor nodes merge
operators with identical inputs to keep the add-node menu small. The add-node search
groups entries by category path (for example **Geometry / Combine**):

| Category | Nodes |
| --- | --- |
| Geometry/Primitives | Sphere, Box (with optional rounding), Torus, Cylinder, Capsule, Cone, Plane, Ellipsoid, Pyramid, Hex Prism, Link |
| Geometry/Transforms | Translate, Rotate, Scale, Mirror |
| Geometry/Combine | Boolean (Union/Subtract/Intersect), Smooth Union, Smooth Subtract, Smooth Intersect, Union List, Smooth Union List |
| Geometry/Modifiers | Round, Shell, Displace Noise, Twist, Elongate |
| Geometry/Repetition | Repeat Cartesian, Repeat Radial |
| Geometry/Fractals | Mandelbulb, Menger Sponge, Mandelbox |
| Geometry/Material | Set Material |
| Geometry/Parameters | Control |
| Output | Geometry Output |
| Input | Float, Vector 3, Vector 4, Color |
| Math | Add, Subtract, Multiply, Divide, Modulo, Round, Lerp, Inverse Lerp, Quaternion to Euler, Euler to Quaternion (plus the rest of the shared base node library) |
| Math/Trig | Sin, Cos, Tangent, Asin, Acos, Atan (radians, float/vector) |

The merged nodes are semantic conveniences, not new format operators:
- **Boolean** selects union, subtraction or intersection through its Operation property.
  Existing `.dsdf` subtraction/intersection nodes import as a Boolean node with the right
  operation, and export back to the original opcode.
- **Math** nodes are separate operations (Add, Subtract, Multiply, Divide, Modulo, Round,
  Lerp, Inverse Lerp). Their ports accept float, float2, float3 or float4 values; scalar
  inputs broadcast across vector components, the result follows the widest connected
  input, and numeric results are coerced to a receiving port's concrete type. Divide and
  Modulo return 0 when a divisor component is zero; Round uses nearest-integer rounding.
  The old merged Math node remains loadable for older graphs but is hidden from the add
  menu.
- **Trig** nodes (Sin, Cos, Tangent, Asin, Acos, Atan) use the same polymorphic numeric
  ports and component-wise evaluation. Angles are in radians; Asin/Acos clamp their input
  to the valid `[-1, 1]` domain.
- **Box** is the single box authoring primitive and carries an optional corner radius;
  a rounding radius of zero is an exact box. The separate Box and Rounded Box catalog
  entries were folded into it.
- Superseded node classes remain registered so older `.nodegraph.json` graphs still load,
  but they are hidden from the add-node menu and context menus.

Shape inputs only accept SDF outputs; numeric parameter ports accept float/vector
outputs from value and math nodes. Variable-arity operators (`Union List`,
`Smooth Union List`) expose a single **Shapes** port that accepts any number of
connections.

The side panel's field editor treats **float4 as four numbers** by default, including the
**Vector 4** input node and quaternion ports. Only properties explicitly marked with the
`[Color]` field attribute (the Set Material Base Color and Emission properties) open the
colour picker; this is the same attribute the Properties window uses for component colours.
Field labels sit in the left column and their editor in the right column of the same row,
so long inspectors stay compact.

Node names are fixed because they identify the operation; there is no rename action. User
labels belong to the future node-group feature instead of individual nodes. The editor's
bottom status strip is intentionally absent: transient messages remain on the view model
for tooling/tests, while the canvas and side panel get the extra vertical space.

The **Rotate** node's quaternion port gets a dedicated Euler editor in the inspector:
three circular X/Y/Z dials with degree readouts, an arc and needle showing each angle, and
a **Reset** action. Drag a dial to rotate; the node still stores a normalised quaternion
under the hood, so the inline component values, connections, undo and `.dsdf` export are
unchanged. A drag is one undo step rather than one per pointer move.

### Controls

A **Control** node is a named parameter with a `Default`, `Minimum` and `Maximum`. Its
output can drive any number of scalar parameter ports, which becomes one DSDF `controls`
entry with one target per wired slot. This is the format's "parameter panel" mechanism:
the graph stays constant while a host can animate the value.

Current limitation: a control can only drive a *standalone float* parameter slot. DSDF
also allows targeting one component of a vector parameter (for example x of a box's half
extents); the editor has no float-to-vector-component port yet, so such targets are
imported as baked constants and reported as a warning. The reference frog asset's
`head_width` control is one of these.

### Materials

A **Set Material** node carries a material index plus the material's base colour,
metallic, roughness and emission for the editor preview. On `.dsdf` export the converter
reconstructs the document `materials` table from these nodes; on import each
`set_material` node is filled from the document's material table. Unbound geometry uses a
neutral preview colour.

## Shape preview

The preview pane renders the same field the exporter writes, not an approximation of the
node closures. The primary path is fully interactive: the graph is exported once when it
changes, then the DivisionCompute preview loop renders a frame for every camera move with
no debounce, no low-resolution pass and no deferred full-size refinement. The render
target follows the measured preview surface (2x supersampled where the pixel budget
allows) instead of a fixed 304x228 bitmap, so the image stays sharp when the dock is
scaled or resized.

The renderer is a **DivisionCompute compute shader** (`DsdfPreviewShader`, one thread per
pixel). The document is flattened into a compact postfix stack-machine program
(`DsdfPreviewProgram`): primitives and modifiers become instructions, while transforms and
domain repetition become per-node point chains so the shader can evaluate any nested
transform/repetition graph without recursion. The flattened program and its GPU buffers
are cached while only the camera changes, and back-to-back pointer events coalesce into the
loop, so orbiting, zooming and parameter drags update at the GPU's rate. The HLSL is kept
as a small hand-written template because it needs a dynamic local stack, which the
C#-to-HLSL translator does not emit; the `[Shader]` struct still owns the uniform and
resource layout, and the kernel is compiled through `DivisionShaderCompiler` once and
cached on disk. A typical graph renders a 606x504 side-panel frame in under ten
milliseconds after warm-up.

When the GPU path is unavailable, the graph does not fit the lightweight instruction
budget, or a shader has not finished compiling, the editor falls back to the CPU
raymarcher (hash-consed document evaluator plus the fast shape-closure path), which keeps
its debounced low-resolution-then-refine behaviour. The status line under the preview
reports which backend rendered the current image and the last GPU dispatch cost (`GPU · 8
ms` or `CPU`), and both paths use the same material model: a Lambert diffuse plus
GGX/Smith/Schlick specular metallic/roughness BRDF, a sky ambient and reflection
approximation, additive emission, and tone mapping. That makes Set Material's metallic,
roughness and emission controls read correctly in the preview.

Node thumbnails (the small preview inside `Geometry Output`) use the nested
shape-closure path and the shared CPU rasteriser.

## DSDF integration

DSDF ("Distance Scene Description Format", see the scoping workspace at
`D:\NorthRoc\Project\SDF Format`) describes an analytic SDF as a flat, ordered node list:
an input may only reference an earlier node, so cycles are unrepresentable, and unknown
opcodes degrade to a conservative union of their inputs.

### What is implemented

- **Text form (normative v0.1):** JSON reader and writer in
  `DivisionEngine.Core/Dsdf/`, with strict validation of format/version/units/up/root,
  the SSA input rule, finite parameters, node/parameter/input/control/material/string
  budgets, graph-depth, iteration and repetition budgets.
- **Prototype binary form (`dsdfb`):** the 24-byte `DSDF` header + CBOR container used by
  the reference implementation's sample assets, with CRC-32, bounded zlib inflate
  (decompression-bomb guard), depth limits and strict CBOR typing. The prototype numbers
  itself `1.0`; it is normalised to the 0.1 document model on read.
- **CPU evaluator:** hash-consed (CSE) so `union(a, a)` chained 18 deep is linear in
  distinct nodes, iteratively evaluated so a 4,096-deep legal graph cannot overflow the
  CLR stack. It reports the winning material index as well as the distance.
- **Conformance:** `divisioncli geometrytest` reproduces the published
  `conformance.json` vectors for the frog, synthetic and rock sample assets to well
  within the published 1e-5 relative / 1e-6 absolute tolerance (worst observed ~5e-7).
- **Graph conversion:** `DsdfGraphConverter.Import` builds a native graph from a document
  (operators wired back together, controls recreated, materials applied, automatic
  layered layout). `Export` walks the graph from the `Geometry Output`, bakes evaluated
  numeric values into constants, emits controls and materials, and validates the result.

### Conversion rules

| Native graph | `.dsdf` |
| --- | --- |
| One geometry operator node | One opcode node with positional parameters |
| Float/vector/math nodes feeding parameter ports | Evaluated and baked into constants (reported as a warning) |
| Control node wired to scalar parameter ports | `controls` entry with `[node, param]` targets |
| Set Material node | `set_material` opcode + `materials` entry |
| Geometry Output node | The document `root` |
| Node positions, names, undo history | Native `.nodegraph.json` only (not portable state) |
| Unconnected geometry nodes | Not exported; reported as a warning |

Unknown opcodes are imported as a union fallback with a warning (the format's forward
compatibility rule). Re-exporting such a graph replaces the unknown operator with that
union. The reserved `transform` (0x0104) opcode and a handful of reserved future opcodes
are treated the same way; see `OPS.md` for the v0.1 table.

### Compatibility notes

The C# evaluator follows the published reference implementation where the reference and
the prose specification disagree, because the published conformance vectors were produced
by that implementation and the sample assets were authored against it. Notable decisions:

- `rotate` uses the reference's quaternion composition and does not renormalise the
  quaternion. The reference applies the encoded quaternion; the spec text calls the
  transform `R^-1`. A second convention flag is future work.
- `scale` returns the child field unchanged, like the reference. A renderer that needs a
  guaranteed sphere-tracing step should scale the step conservatively outside the field.
- `displace_noise` adds `amp * noise` without the conservative divisor mentioned in
  `OPS.md`; following the divisor would move the published vectors.
- `hex_prism` extrudes along Z, `link` is a Z-invariant 2D shape, and `repeat_radial`
  accepts but ignores its axis parameter, matching the reference.
- The reference scalar evaluator contains no `mandelbox` implementation (it throws), so
  the engine ports the vectorised reference evaluator's Mandelbox estimator.
- `elongate`, `mirror` and `twist` match the reference formulas.

These are documented in the XML docs on `DsdfShapeOps` and covered by the conformance
test, so a future format revision can add explicit convention switches without breaking
the current assets.

### Asset database

`.dsdf` files are classified as SDF assets by `AssetDatabase`. `SDFAsset.LoadAsync`
parses and validates the document and exposes it as `SDFAsset.Document`; the assets
window itself does not yet open `.dsdf` files in the Geometry Editor (later milestone).

## Testing

Headless (no GPU or window required):

```powershell
dotnet build DivisionEngine.sln
DivisionEngine.Editor.exe --cli geometrytest   # DSDF + graph + preview checks
DivisionEngine.Editor.exe --cli windowtest     # dock layout + window catalog checks
DivisionEngine.Editor.exe --cli nodetest       # base node graph checks
```

`geometrytest` writes the round-tripped frog asset and two preview PNGs under
`artifacts/geometry-editor/` (`frog.png`, `starter-graph.png`).

Interactive smoke test (opens the real editor, opens the window through the View menu
with UI Automation, screenshots, edits nodes, then closes):

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File tools\geometry-editor-ui.ps1
```

Screenshots are written to `artifacts/geometry-editor/gui/`.

## Files

| Path | Purpose |
| --- | --- |
| `DivisionEngine.Core/Dsdf/DsdfTypes.cs` | Document model and limits. |
| `DivisionEngine.Core/Dsdf/DsdfOperators.cs` | Permanent opcode table and parameter metadata. |
| `DivisionEngine.Core/Dsdf/DsdfReader.cs`, `DsdfWriter.cs` | JSON text form and prototype `dsdfb` reader. |
| `DivisionEngine.Core/Dsdf/DsdfValidator.cs` | Reader checklist and budgets. |
| `DivisionEngine.Core/Dsdf/DsdfEvaluator.cs` | Hash-consed, iterative CPU evaluator. |
| `DivisionEngine.Core/Dsdf/DsdfShapeOps.cs` | Shared scalar formulas used by the evaluator and node closures. |
| `DivisionEngine.Core/Dsdf/DsdfGraphConverter.cs` | Graph <-> document conversion. |
| `DivisionEngine.Core/Dsdf/DsdfPreviewProgram.cs` | Flattens a document into the GPU preview stack machine. |
| `DivisionEngine.Core/Rendering/DsdfPreviewShader.cs` | DivisionCompute preview shader layout and hand-written HLSL template. |
| `DivisionEngine.Core/Nodes/Geometry/` | Geometry operator node classes (some superseded variants are loadable but hidden from the add menu), output node, control node and opcode catalog. |
| `DivisionEngine/NodeEditor/GeometryEditorViewModel.cs` | Geometry Editor window behaviour, starter graph, import/export, preview scheduling. |
| `DivisionEngine/NodeEditor/GeometryPreviewRenderer.cs` | CPU fallback raymarcher, BRDF and bitmap helper. |
| `DivisionEngine/NodeEditor/DsdfComputePreview.cs` | DivisionCompute device, shader compile, dispatch and GPU readback. |
| `DivisionEngine/Controls/EulerRotationControl.cs` | Inspector dial control for the Rotate node's quaternion port. |
| `DivisionEngine/CLI/GeometryTest.cs` | Headless regression suite. |
| `DivisionEngine/CLI/TestAssets/` | DSDF sample assets and published conformance vectors used by tests. |

## Technical references

Two recent papers are listed in the NorthRoc technical references as relevant to node
systems and inform the next performance milestone:

- *Lipschitz Pruning: Hierarchical Simplification of Primitive-Based SDFs*
  (Barbier et al., CGF 2025, [doi:10.1111/cgf.70057](https://doi.org/10.1111/cgf.70057)) —
  conservative Lipschitz hierarchy over primitive trees so whole subtrees can be skipped
  per march step. Needs addressable subtrees and per-operator bounds.
- *Accelerating Signed Distance Functions* (Hubert-Brierre et al., CGF 2025,
  [doi:10.1111/cgf.70258](https://doi.org/10.1111/cgf.70258)) — proxy nodes and
  continuous LOD inside the SDF graph plus normal warping. Needs a view-dependent
  evaluation context; a good future fit for the CPU preview first.

The current milestone deliberately implements the format, the node library, the editor
and a correct preview before any pruning/LOD work. The natural next steps are: per-node
conservative Lipschitz bounds feeding the preview step size, a graph -> GPU emitter so
the graph can render in the Environment window, and vector-component control targets.
