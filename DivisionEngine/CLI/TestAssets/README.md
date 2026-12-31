# DSDF conformance test assets

These files come from the Division Engine DSDF format scoping workspace
(`D:\NorthRoc\Project\SDF Format\`) and are used by `divisioncli geometrytest` to check
that the C# reader, validator, evaluator and graph converter agree with the published
reference implementation.

| File | Origin | What it tests |
| --- | --- | --- |
| `frog.dsdf` | `samples/frog.dsdf` | Prototype binary container, 146 nodes, 4 materials, 1 control, transforms and smooth CSG. |
| `rock_from_mesh.dsdf` | `samples/rock_from_mesh.dsdf` | 1,554 nodes: 776 sphere covering + translate + hard union list. |
| `rock_from_mesh_smooth.dsdf` | `samples/rock_from_mesh_smooth.dsdf` | 1,554 nodes: 776 sphere covering + translate + smooth union list. |
| `synthetic_1991.dsdf` | `samples/synthetic_1991.dsdf` | 1,991 nodes: generated mix of primitives, transforms, smooth unions, noise and hex prisms. |
| `synthetic_233.dsdf` | `samples/synthetic_233.dsdf` | Prototype binary container with rounded boxes, tori, ellipsoids, noise, rotations and hex prisms. |
| `synthetic_794.dsdf` | `samples/synthetic_794.dsdf` | 794 nodes: generated mix of primitives, transforms, smooth unions, noise and hex prisms. |
| `conformance.json` | `conformance.json` | Published distance samples for every workspace sample asset (12 points each). |

The assets are CC0-1.0 per their `meta.license` field (reference assets built by the
format prototype). They are test data only; the runtime never loads them.

All six sample assets and all 72 published vectors are checked by `geometrytest`. The
published vectors for the three `synthetic_*` assets still encode the prototype
`hex_prism` formula, which subtracts the prism radius twice; the engine uses the corrected
bounded formula (pinned by `DemoLibraryTest.HexPrismIsBounded`). `GeometryTest` therefore
records the 19 affected vectors explicitly as known hex-prism deviations and fails on any
unexpected mismatch or stale override. Remove those entries once OPS/reference and
`conformance.json` are updated upstream.
