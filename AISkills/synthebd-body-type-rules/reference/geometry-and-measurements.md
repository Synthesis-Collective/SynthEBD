# Geometry and measurements

## The zeroed body is the reference

All geometry is defined in **sliders-0 space**: the raw vertex positions of the body built with every slider at
0 (a "Zeroed Sliders" BodySlide build). At scan time SynthEBD deforms that mesh with each preset's slider
morphs at each weight slot, and evaluates the measurements on the result. Boxes and regions select vertices
on the zeroed mesh, so the same skin is read on every preset.

- **Axes (viewer space):** Y is up; the model faces **−Z**, so smaller Z is in front and larger Z is behind;
  **+X is the NPC's right**. (NIF to viewer: `(x, y, z)` becomes `(x, z, −y)`.) Seen from the front, +X is on
  the screen's left, which is why names written from the viewer's side end up reversed.
- **The base body must be the zeroed build.** A body built from a non-zero preset is off by up to about a
  unit, enough to move key vertices onto the wrong skin. The scan deforms whichever body NIF wins in the mod
  manager. The profile's base-mesh anchors catch a different body before a scan. If the user says "Yes, scan
  anyway", the cache mixes two bodies. Purge and re-scan instead.
- Units are game units (raw mesh units). Volumes are in cubic units, so they scale with the cube of size.

## Key vertices

A key vertex is a named point that measurements read. Every key vertex has `Name`, `ShapeName` (the mesh shape,
e.g. `3BA`), `Strategy`, and the fields that strategy uses.

| Strategy | How it picks | Use for |
|---|---|---|
| `Coordinate` | Stored zeroed-space position (`CoordX/Y/Z`). Resolves to a vertex within 0.001, otherwise to the surface point under it (barycentric). `VertexIndex` is only a hint. | One exact landmark the user picked ("Pick as coordinate"). Stable when the mesh is renumbered, so it survives porting. **Preferred for fixed landmarks.** |
| `BoundingBox` | A box (`BoxMin/Max X/Y/Z`, sliders-0 space) plus a `Criterion` that picks one vertex inside it on the *deformed* body | Landmarks whose position moves with the preset: widest hip, narrowest waist, frontmost belly |
| `Region` | Same criteria, but the candidates are a named region's member vertices (`RegionRefName`) | When a box would catch other body parts, e.g. a bust that sags into a waist box |
| `Explicit` | A raw `VertexIndex` | Avoid: breaks when the mesh changes |

**Criteria** (BoundingBox and Region):
- Extremes: `MaxX`, `MinX`, `MaxY`, `MinY`, `MaxZ`, `MinZ`.
- Waist pinch and hip bulge: `PinchMinX`/`PinchMaxX`, `BulgeMinX`/`BulgeMaxX`, and `PinchMinZ`/`PinchMaxZ`
  for depth.
- Paired variants: `PinchPairMinX`/`MaxX`, `BulgePairMinX`/`MaxX`. Two sibling rows with the same shape and box
  pick from the **same horizontal band**, so a distance between them is an honest width, not a diagonal.
  **Use the paired variants for widths.**
- One side of the centre line: `…LeftOfX` / `…RightOfX`.
- `…AtCenter`, a thin tube on the centre line, for the sternum, navel and spine.
- `BoneTransition…` (+ `Pair`): where skin weighting changes from one bone to the next, e.g. at a joint.

Each criterion has a plain-language tooltip in the editor. When unsure what a criterion does, read it there or
in `BodyTypeProfile.cs`.

## Regions

A region is a named box of skin used by volumes, girths, traces and Region key vertices:
- `Name`, `ShapeName`, `BoxMin/Max X/Y/Z` (sliders-0 space), optional rotation `RotX/Y/Z` (degrees);
- `ExpectedCapCount`: 1 for a bump such as a bust, 2 for a limb section; a mismatching loop count is rejected
  while editing;
- `CapMode`: `FlatPlane`, the default "salami cut", or `AnatomicalFan`;
- `VertexEdits`: per-vertex additions and removals layered on the box, stored by position with an
  `IndexHint`. With edits, membership becomes vertex-exact instead of an analytic clip.
- `DefiningPresetLabel` and `DefiningWeight`: the preset and weight shown while the region was drawn. The label
  is a record only and isn't in the fingerprint. The weight matters: the editor stores and matches vertex
  edits on the zeroed mesh at that weight. Clear a third-party preset name before sharing, but keep the
  weight.

Mirror pairs (Left/Right bust) should be exact mirrors across X = 0. Check the mirror after any edit.

## Measurement kinds

| Kind | Reads | Value |
|---|---|---|
| `PointDistance` | 2 key vertices | 3D distance |
| `AxisDistance` | 2 key vertices + `Axis` | Absolute distance along X, Y or Z |
| `SignedPointDistance` / `SignedAxisDistance` | 2 key vertices + `Axis` | Distance whose sign says which side B is on |
| `RatioDistance` | 4 key vertices (A, B, C, D) + optional `NumeratorAxis` / `DenominatorAxis` | \|AB\| / \|CD\| |
| `Angle` | 4 key vertices + optional `AngleViewAxis` (X = side, Y = top, Z = front view) | Angle between A→B and C→D |
| `RegionVolume` | 1 region | Enclosed volume of the region |
| `Girth` | 1 region + `GirthAggregate` (Max, Min, Mean) + `GirthStep` | Tape-measure circumference of horizontal slices (convex hull, so it bridges gaps between bust or thighs like a real tape) |
| `TorsoTrace` | Bust region + 4 key vertices (3 sternum, 1 widest chest) + `TraceMetric` | Torso outline with the bust taken out: `StemWindowFlare`, `StemWindowLength`, `LatFlare` |
| `MidlineProfile` | Thin centre-line strip region + 0–1 key vertex + `ProfileMetric` | Side contour of the belly: `LowerBellyBulge`, `LowerBellySignedBulge`, `BellyDepth`, `BellyLead`, `BellySagitta`, `BellyCrease` |
| `MeasurementRatio` | `MeasurementRefNames` [numerator, denominator] | One measurement divided by another |

Every measurement also has `Enabled`. A disabled measurement keeps its definition but isn't cached and can't
be read by rules. It can still be an operand of an enabled ratio. Disable every measurement no rule reads:
each costs cache space on every slice.

## Choosing measurements that survive

- **Start from the user's cue.** "The waist pinches in below the bust" names a landmark pair and a comparison.
  Write the measurement that reads exactly that.
- **Ratios of similar-sized lengths** cancel overall body size and stay readable: waist width over hip width,
  not raw waist width. Perception is relative: hips look wide next to the waist; thighs look full next to
  the waist or the butt.
- **Check what a measurement responds to.** Morph each candidate on the zeroed body by single sliders. Report
  its response to the slider it should track *and* to the confounders: overall mass sliders, muscle sliders
  and arm or leg reshapers. A volume can't tell muscle from fat, for example, and mass sliders move nearly
  everything.
- **Look at it on the body.** The Measurements tab's **Show Measurements** overlay draws the lines and paths.
  Check them on a few extreme presets: a path can follow a concavity, catch the wrong body part, or snap to
  an odd vertex. At any outlier value, check where the key vertices landed before trusting the number.
- **Prefer a measure with a visible meaning** over a searched combination that happens to fit the reads. A
  fit with no outline meaning doesn't generalise.
- **Occlusion is real.** A large bust can hide the abs, the arms or the belly from the user's view. Reads on
  such bodies carry little signal, so don't bend a rule to fit them.

## Naming conventions

Measurements, key vertices and regions are shown to end users in the editor, so name them for a lay audience:
- **Plain English in Title Case**, e.g. `Waist to Hip`, `Right Bust Volume`, `Lower Belly Front`. Not snake_case.
- **Left and Right mean the NPC's own side** (+X is the NPC's right). Put the side first: `Left Calf`.
- Spell out direction: `Front` and `Rear`, not `_F` and `_R`, because `R` is ambiguous with Right.
- Anatomical words that describe the shape (`Bust`, `Butt`, `Lower Belly`, `Front of the Chest`).
- Names are matched exactly (case-sensitive), so a rename must update every reference: measurements' vertex,
  region and measurement refs, key vertices' region refs, and rule conditions. A rename also re-measures
  everything that reads the renamed item (see `rule-file-format.md`, "The measurement cache").
