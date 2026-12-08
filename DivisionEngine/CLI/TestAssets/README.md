# DSDF conformance test assets

These files come from the Division Engine DSDF format scoping workspace
(`D:\NorthRoc\Project\SDF Format\`) and are used by `divisioncli geometrytest` to check
that the C# reader, validator, evaluator and graph converter agree with the published
reference implementation.

| File | Origin | What it tests |
| --- | --- | --- |
| `frog.dsdf` | `samples/frog.dsdf` | Prototype binary container, 146 nodes, 4 materials, 1 control, transforms and smooth CSG. |
| `synthetic_233.dsdf` | `samples/synthetic_233.dsdf` | Prototype binary container with rounded boxes, tori, ellipsoids, noise and rotations. |
| `rock_from_mesh_smooth.dsdf` | `samples/rock_from_mesh_smooth.dsdf` | 1,554 nodes: 776 sphere covering + translate + smooth union list. |
| `conformance.json` | `conformance.json` | Published distance samples for every workspace sample asset (12 points each). |

The assets are CC0-1.0 per their `meta.license` field (reference assets built by the
format prototype). They are test data only; the runtime never loads them.
