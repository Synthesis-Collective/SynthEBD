using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;

namespace SynthEBD;

/// <summary>
/// Authoring data for the BodySlide Classifier's 3D-mesh measurement pipeline.
///
/// A profile is authored once per body type (CBBE 3BA, BHUNP, HIMBO, ...) and re-used across
/// every BodySlide preset that shares that body's topology. Key vertices, measurement
/// definitions, and classifier rules all live here; the evaluator (Phase 5) reads them to
/// produce <see cref="AnnotatedDescriptorSignature"/>s with <c>Source = Classifier</c> that
/// merge into <see cref="BodySlideSetting.BodyShapeDescriptorsByWeight"/>.
///
/// Profiles reference a <see cref="BodyTypeRegistryEntry.Name"/> via <see cref="BodyTypeName"/>
/// so they stay in sync with the installed-body detection in <see cref="Settings_OBody.BodyTypeRegistry"/>.
/// </summary>
[DebuggerDisplay("{Name} ({BodyTypeName}) -- {KeyVertices.Count} verts / {Measurements.Count} meas / {Rules.Count} rules")]
public class BodyTypeProfile
{
    /// <summary>Stable identifier for this profile. Used to reference it from other settings without relying on Name.</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>Display name shown in the editor UI.</summary>
    public string Name { get; set; } = "";

    /// <summary>
    /// Body type this profile applies to. Matches <see cref="BodyTypeRegistryEntry.Name"/>
    /// (e.g. "CBBE 3BA"). Empty = unassigned / authoring in progress.
    /// </summary>
    public string BodyTypeName { get; set; } = "";

    /// <summary>
    /// Topology fingerprint captured at authoring time. Used to warn when a preset about to
    /// be classified has a different vertex layout than the profile was built against
    /// (e.g. user authored against CBBE 3BA but a preset references a UUNP shape).
    /// </summary>
    public TopologyFingerprint Fingerprint { get; set; } = new();

    /// <summary>
    /// Hidden reference points on the body this profile is scanned on. Never shown in the UI: captured when the
    /// profile is created (or by its first scan), compared before each scan by <see cref="BaseMeshAnchorCheck"/>,
    /// and replaced only when the user accepts a different body.
    /// </summary>
    public List<BaseMeshAnchor> BaseMeshAnchors { get; set; } = new();

    /// <summary>
    /// Named vertex handles keyed into the body mesh. Indices are stable across presets that
    /// share topology, so authoring once and re-using is correct.
    /// </summary>
    public List<NamedKeyVertex> KeyVertices { get; set; } = new();

    /// <summary>
    /// Named box regions referenced by <see cref="MeasurementKind.RegionVolume"/> measurements.
    /// Like a <see cref="KeyVertexStrategy.BoundingBox"/> key vertex, only the mesh-local AABB is
    /// persisted; the surface patch, boundary loops, and cap topology are recomputed each session
    /// from (box + sliders-0 mesh) by <c>RegionVolumeEvaluator.ResolveRegion</c>, so the region
    /// survives body-mod updates that shift vertex indices.
    /// </summary>
    public List<NamedRegion> Regions { get; set; } = new();

    /// <summary>
    /// Measurement definitions. Each produces a single float per (preset, weight) evaluation.
    /// </summary>
    public List<MeasurementDefinition> Measurements { get; set; } = new();

    /// <summary>
    /// Classifier rules. Each maps a DNF predicate over measurement values to one
    /// <see cref="BodyShapeDescriptor.LabelSignature"/>. When the predicate matches, the
    /// evaluator emits that descriptor with <c>Source = Classifier</c>.
    /// </summary>
    public List<MeasurementRule> Rules { get; set; } = new();

    /// <summary>
    /// Optional per-Category fallback descriptor value. Key = descriptor Category, Value = the
    /// descriptor Value a preset receives for that Category when <b>no</b> <see cref="Rules"/> rule
    /// in the same Category matched during evaluation. A Category absent from this map has no default
    /// (the pre-feature behavior — a preset matching no rule in the Category simply gets no descriptor
    /// for it). Authored on the editor's Rules tab via the per-value "Make Default" checkbox; at most
    /// one Value per Category may be the default (a dictionary keyed by Category enforces this).
    /// <para>Applied by <see cref="BodySlideMeasurementEvaluator.Evaluate"/> (and the editor's
    /// cache-rederive path) <i>after</i> the rule pass, emitted with <c>Source = Classifier</c> exactly
    /// like a rule-produced descriptor, so it merges into and persists in
    /// <see cref="BodySlideSetting.BodyShapeDescriptorsByWeight"/> identically. Empty by default so
    /// existing profiles deserialize unchanged.</para>
    /// </summary>
    public Dictionary<string, string> DefaultDescriptorValuesByCategory { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Per-preset descriptor annotations from the new "Label-then-suggest" workflow. Each entry
    /// records the full descriptor signatures the user assigned to one (preset, gender, weight)
    /// slice. Persisted as drafts and used as input to the Suggest Measurements / Suggest Rules
    /// algorithms. Never consumed by the evaluator directly.
    /// <para><b>Not part of the shareable rule file.</b> These are the user's own verdicts, so they
    /// persist in <see cref="Settings_OBody.PresetAnnotations"/> (keyed by body type) and are attached
    /// to the in-memory profile by the editor; <c>[JsonIgnore]</c> keeps them out of
    /// <see cref="BodyTypeRuleSet"/> files.</para>
    /// </summary>
    [JsonIgnore]
    public List<PresetAnnotation> PresetAnnotations { get; set; } = new();

    /// <summary>
    /// Persisted preferences for the Label-then-suggest UI: which weight slots to enumerate,
    /// which measurement columns are visible in the annotation table, and which algorithms
    /// the Suggest Measurements / Suggest Rules panels default to.
    /// <para>UI state, not rules: persisted in <see cref="Settings_OBody.AnnotatorPrefsByBodyType"/>
    /// and kept out of <see cref="BodyTypeRuleSet"/> files, like <see cref="PresetAnnotations"/>.</para>
    /// </summary>
    [JsonIgnore]
    public AnnotatorPreferences AnnotatorPrefs { get; set; } = new();
}

/// <summary>
/// Lightweight signature used to detect when a preset's mesh topology differs from what the
/// profile was authored against. Not a cryptographic hash -- the goal is just to flag
/// obvious mismatches (e.g. different body mod entirely), not to detect every morph change.
/// </summary>
public class TopologyFingerprint
{
    /// <summary>Total vertex count across all body shapes at capture time.</summary>
    public int VertexCount { get; set; } = 0;

    /// <summary>Per-shape vertex counts (shape name -> count). Lets the evaluator detect a mismatched shape even if the total happens to collide.</summary>
    public Dictionary<string, int> ShapeVertexCounts { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// A handful of representative vertex indices sampled at capture time. Reserved for a
    /// future position-hash check; currently unused by the evaluator but persisted so older
    /// profiles remain valid if that check is added later.
    /// </summary>
    public List<int> SampleIndices { get; set; } = new();
}

/// <summary>How a <see cref="NamedKeyVertex"/> selects its target vertex at evaluation time.</summary>
public enum KeyVertexStrategy
{
    /// <summary>Use the stored <see cref="NamedKeyVertex.VertexIndex"/> as-is. Legacy behavior.</summary>
    Explicit = 0,

    /// <summary>Scan all vertices inside a mesh-local AABB and pick by
    /// <see cref="NamedKeyVertex.Criterion"/>. Lets a single entry track an anatomical feature
    /// (widest X in hip band, frontmost Z on breast, etc.) across BodySlide presets even when
    /// the extremal vertex migrates to a neighbor index.</summary>
    BoundingBox = 1,

    /// <summary>Scan the vertices belonging to a named <see cref="NamedRegion"/> (referenced by
    /// <see cref="NamedKeyVertex.RegionRefName"/>) and pick by <see cref="NamedKeyVertex.Criterion"/>,
    /// exactly as <see cref="BoundingBox"/> does but with the candidate set scoped to the region's
    /// member vertices (its box ∪ additive edits \ subtractive edits, resolved in zeroed space)
    /// instead of an axis-aligned box stored on the row. Band/centerline/bone criteria derive their
    /// geometric frame from the AABB of the member vertices' deformed positions.</summary>
    Region = 2,

    /// <summary>A hybrid of <see cref="Explicit"/> and <see cref="Region"/>: the author picks one exact
    /// vertex in the viewer like Explicit, but instead of the raw index the vertex's <b>zeroed-space
    /// position</b> (<see cref="NamedKeyVertex.CoordX"/>/<see cref="NamedKeyVertex.CoordY"/>/<see cref="NamedKeyVertex.CoordZ"/>,
    /// captured on the sliders-0 mesh at weight 0) is stored. At evaluation the position is resolved on the
    /// current zeroed mesh by <c>MeasurementMath.ResolveCoordinateAnchor</c> -- the vertex at that position, or
    /// else the closest surface point (triangle + barycentrics) -- and the matching <em>deformed</em> position
    /// is used for the measurement. This makes the handle agnostic
    /// to the actual vertex index — and to index renumbering when a body type variant is built — while
    /// still naming a single precise point rather than a region + criterion.
    /// <see cref="NamedKeyVertex.VertexIndex"/> is kept only as a non-authoritative match hint /
    /// resolved-index cache, exactly as for <see cref="BoundingBox"/>.</summary>
    Coordinate = 3,
}

/// <summary>Extremum to select inside a <see cref="KeyVertexStrategy.BoundingBox"/> region.
/// Operates on mesh-local axes (NIF: X = left-right, Y = up-down, Z = front-back). The default
/// model orientation in the viewer is facing the -Z direction, so smaller Z = in front of the
/// body (toward the viewer / "Min Z = front-most"), larger Z = behind the body ("Max Z = back-most").
/// <para>The <c>Pinch*</c> / <c>Bulge*</c> values scan the box's Y range in slices and pick the
/// silhouette vertex whose X is closest to (pinch) or farthest from (bulge) the midline —
/// suitable for waist-pinch and widest-hip anchors respectively.</para>
/// <para>The <c>*Pair*X</c> values require a sibling row in the same profile with the opposite
/// pair criterion and identical ShapeName + box coordinates. When a sibling is present the
/// two rows jointly scan the shared box and pick vertices from the <em>same Y-slice</em> — the
/// slice that minimizes (pinch) or maximizes (bulge) <c>maxX - minX</c>. This guarantees a
/// <c>PointDistance</c> between the pair measures horizontal thickness rather than a diagonal
/// across different Y-levels. When no sibling is found the row gracefully falls back to its
/// non-paired equivalent (<c>PinchPairMinX</c> → <c>PinchMinX</c>, etc.).</para></summary>
public enum BoundingBoxCriterion
{
    // DisplayName = short label shown on the closed picker button and the TreeView leaf.
    // Description = long, plain-language tooltip: how it picks, what it's good for, how
    // many vertices it selects. The TreeView's category grouping (Axis Extremes /
    // Mirrored Across Midline / Waist Pinch / Hip Bulge / Paired Pinch & Bulge /
    // Centerline-Anchored) lives in BoundingBoxCriterionTree.cs alongside this enum.
    [ShortLabel("Rightmost (Max X)")]
    [Description("Picks the single vertex inside the box with the largest X coordinate — the one furthest to the model's right. Use for: rightmost-shoulder, right-hip-side, outer right bicep. Selects 1 vertex.")]
    MaxX = 0,
    [ShortLabel("Leftmost (Min X)")]
    [Description("Picks the single vertex inside the box with the smallest X coordinate — the one furthest to the model's left. Use for: leftmost-shoulder, left-hip-side, outer left bicep. Selects 1 vertex.")]
    MinX = 1,
    [ShortLabel("Highest (Max Y)")]
    [Description("Picks the single vertex inside the box with the largest Y coordinate — the highest one. Use for: top-of-head, top-of-bust, peak of shoulder. Selects 1 vertex.")]
    MaxY = 2,
    [ShortLabel("Lowest (Min Y)")]
    [Description("Picks the single vertex inside the box with the smallest Y coordinate — the lowest one. Use for: bottom-of-foot, bottom-of-bust fold, bottom of buttock. Selects 1 vertex.")]
    MinY = 3,
    [ShortLabel("Backmost (Max Z)")]
    [Description("Picks the single vertex inside the box with the largest Z coordinate — the one furthest back. (The default model orientation faces -Z, so larger Z = behind the body.) Use for: spine-back, sacrum-back, back-of-buttock. Selects 1 vertex.")]
    MaxZ = 4,
    [ShortLabel("Frontmost (Min Z)")]
    [Description("Picks the single vertex inside the box with the smallest Z coordinate — the one furthest forward. (The default model orientation faces -Z, so smaller Z = in front of the body.) Use for: nipple-front, navel, belly-front. Selects 1 vertex.")]
    MinZ = 5,
    [ShortLabel("Waist-pinch Left")]
    [Description("Slices the box's vertical range into thin horizontal bands, finds the band where the body's left silhouette sits closest to the centerline (the narrowest band), then picks that band's left-side vertex. Use for: marking the inner edge of the left waist on a body whose waist height varies between presets. Selects 1 vertex. For honest left-to-right waist-width measurement, prefer the Paired variant — it guarantees the left and right picks come from the same horizontal band.")]
    PinchMinX = 6,
    [ShortLabel("Waist-pinch Right")]
    [Description("Mirror of Waist-pinch Left: scans for the narrowest horizontal band and picks that band's right-side vertex. Selects 1 vertex. For waist-width measurement, prefer the Paired variant.")]
    PinchMaxX = 7,
    [ShortLabel("Hip-bulge Left")]
    [Description("Slices the box's vertical range into thin horizontal bands, finds the band where the body's left silhouette sits furthest from the centerline (the widest band), then picks that band's left-side vertex. Use for: marking the outer edge of the left hip on a body whose widest-hip height varies between presets. Selects 1 vertex. For honest left-to-right hip-width measurement, prefer the Paired variant.")]
    BulgeMinX = 8,
    [ShortLabel("Hip-bulge Right")]
    [Description("Mirror of Hip-bulge Left: scans for the widest horizontal band and picks that band's right-side vertex. Selects 1 vertex. For hip-width measurement, prefer the Paired variant.")]
    BulgeMaxX = 9,
    [ShortLabel("Paired Waist-pinch Left")]
    [Description("Co-operates with a sibling row using 'Paired Waist-pinch Right' that shares the same Shape and box. The two rows together scan the box, find the single horizontal band where the body is narrowest, and pick from THAT band — left row gets the left-side vertex, right row gets the right-side vertex. The joint scan guarantees both picks come from the same height, so a PointDistance between them measures honest horizontal waist width rather than a diagonal across different heights. Use for: waist-width measurement landmarks. Selects 1 vertex per row; the pair selects 2 at the same Y. Without a sibling, falls back to plain Waist-pinch Left.")]
    PinchPairMinX = 10,
    [ShortLabel("Paired Waist-pinch Right")]
    [Description("Sibling of Paired Waist-pinch Left — see that entry for the joint-band mechanic. Selects 1 vertex per row; the pair selects 2.")]
    PinchPairMaxX = 11,
    [ShortLabel("Paired Hip-bulge Left")]
    [Description("Co-operates with a sibling row using 'Paired Hip-bulge Right' that shares the same Shape and box. The two rows together scan the box, find the single horizontal band where the body is widest, and pick from THAT band — left row gets the left-side vertex, right row gets the right-side vertex. Guarantees honest left-to-right hip-width measurement. Use for: hip-width landmarks. Selects 1 vertex per row; the pair selects 2. Without a sibling, falls back to plain Hip-bulge Left.")]
    BulgePairMinX = 12,
    [ShortLabel("Paired Hip-bulge Right")]
    [Description("Sibling of Paired Hip-bulge Left — see that entry for the joint-band mechanic. Selects 1 vertex per row; the pair selects 2.")]
    BulgePairMaxX = 13,
    [ShortLabel("Lowest on Left Half (X<0)")]
    [Description("Among vertices in the box whose X coordinate is negative (the model's left half), picks the one with the smallest Y — the lowest one on that side. Typically authored together with its right-half twin so the two rows together capture both sides of a symmetric feature. Use for: bottom-of-left-bust, lowest-fold of left shoulder, bottom of left buttock. Selects 1 vertex per row; the pair selects 2.")]
    MinYLeftOfX = 14,
    [ShortLabel("Lowest on Right Half (X>=0)")]
    [Description("Mirror of 'Lowest on Left Half': picks the lowest vertex on the model's right side. Selects 1 vertex per row; the pair selects 2.")]
    MinYRightOfX = 15,
    [ShortLabel("Highest on Left Half (X<0)")]
    [Description("Among vertices in the box whose X coordinate is negative (the model's left half), picks the one with the largest Y — the highest one on that side. Typically authored together with its right-half twin. Use for: top-of-left-bust, peak of left shoulder, top of left thigh. Selects 1 vertex per row; the pair selects 2.")]
    MaxYLeftOfX = 16,
    [ShortLabel("Highest on Right Half (X>=0)")]
    [Description("Mirror of 'Highest on Left Half': picks the highest vertex on the model's right side. Selects 1 vertex per row; the pair selects 2.")]
    MaxYRightOfX = 17,
    [ShortLabel("Frontmost on Left Half (X<0)")]
    [Description("Among vertices in the box whose X coordinate is negative (the model's left half), picks the one with the smallest Z — the one furthest forward on that side. (Model faces -Z, so smaller Z = in front.) Use for: front of left bust, front of left bicep. Authored together with its right-half twin. Selects 1 vertex per row; the pair selects 2.")]
    MinZLeftOfX = 18,
    [ShortLabel("Frontmost on Right Half (X>=0)")]
    [Description("Mirror of 'Frontmost on Left Half': picks the front-most vertex on the model's right side. Selects 1 vertex per row; the pair selects 2.")]
    MinZRightOfX = 19,
    [ShortLabel("Backmost on Left Half (X<0)")]
    [Description("Among vertices in the box whose X coordinate is negative (the model's left half), picks the one with the largest Z — the one furthest back on that side. (Model faces -Z, so larger Z = behind.) Use for: back-of-left-buttock, back of left tricep. Authored together with its right-half twin. Selects 1 vertex per row; the pair selects 2.")]
    MaxZLeftOfX = 20,
    [ShortLabel("Backmost on Right Half (X>=0)")]
    [Description("Mirror of 'Backmost on Left Half': picks the back-most vertex on the model's right side. Selects 1 vertex per row; the pair selects 2.")]
    MaxZRightOfX = 21,
    [ShortLabel("Rightmost on Centerline")]
    [Description("Restricts the search to vertices whose Y AND Z coordinates both fall in the middle third of the box (a tubular column running through the box along X), then picks the one with the largest X inside that tube. Use for: side-of-waist landmarks that should sit at the body's vertical mid-height and depth-center rather than at a corner of the box. Selects 1 vertex.")]
    MaxXAtCenter = 22,
    [ShortLabel("Leftmost on Centerline")]
    [Description("Mirror of 'Rightmost on Centerline': restricts the search to the central Y/Z tube and picks the smallest X. Selects 1 vertex.")]
    MinXAtCenter = 23,
    [ShortLabel("Highest on Centerline")]
    [Description("Restricts the search to vertices whose X AND Z coordinates both fall in the middle third of the box (a tubular column running through the box along Y), then picks the one with the largest Y inside that tube. Use for: top-of-head, peak of bust at the body's mid-line, top-of-shoulder — top landmarks that should sit on the body's centerline rather than at a corner of the box. Selects 1 vertex.")]
    MaxYAtCenter = 24,
    [ShortLabel("Lowest on Centerline")]
    [Description("Mirror of 'Highest on Centerline': restricts the search to the central X/Z tube and picks the smallest Y. Selects 1 vertex.")]
    MinYAtCenter = 25,
    [ShortLabel("Backmost on Centerline")]
    [Description("Restricts the search to vertices whose X AND Y coordinates both fall in the middle third of the box (a tubular column running through the box along Z), then picks the one with the largest Z inside that tube. (Model faces -Z, so larger Z = behind.) Use for: spine landmarks, upper-back peak, sacrum-back — rear landmarks that should sit on the body's centerline rather than at a corner of the box. Selects 1 vertex.")]
    MaxZAtCenter = 26,
    [ShortLabel("Frontmost on Centerline")]
    [Description("Restricts the search to the central X/Y tube and picks the smallest Z. (Model faces -Z, so smaller Z = in front.) Use for: navel, nipple, peak-of-belly — front protrusion landmarks that should sit on the body's centerline rather than at a corner of the box. Selects 1 vertex.")]
    MinZAtCenter = 27,
    [ShortLabel("Bone Transition Left (Min X)")]
    [Description("Finds the anatomical seam between two rigged body parts by following the skinning data. Identifies the dominant bone of the vertex closest to the box center (the 'root' bone), then walks vertices on the X<center side outward and returns the last vertex that still belongs to the root bone — i.e. the last vertex on the inboard side before the boundary into a neighboring bone region. Use for: left underarm (root=spine, neighbor=arm), wrist, ankle, neck-base, hip socket — any anatomical landmark that sits on a bone-weight boundary. Robust across body types because the algorithm reads the rig, not the silhouette. Each side is picked independently, so the left and right rows may land at slightly different Y heights — use the Paired variant when you need both picks at the same Y. Selects 1 vertex. Falls back to plain Leftmost (Min X) on unskinned shapes.")]
    BoneTransitionMinX = 28,
    [ShortLabel("Bone Transition Right (Max X)")]
    [Description("Mirror of 'Bone Transition Left': walks vertices on the X>center side outward from the box-center vertex and returns the last vertex still belonging to the root bone before the boundary into a neighboring bone region. Use for: right underarm (root=spine, neighbor=arm), and mirrored siblings of every Bone Transition Left use case. Each side is picked independently. Selects 1 vertex. Falls back to plain Rightmost (Max X) on unskinned shapes.")]
    BoneTransitionMaxX = 29,
    [ShortLabel("Paired Bone Transition Left (joint-Y)")]
    [Description("Co-operates with a sibling row using 'Paired Bone Transition Right' that shares the same Shape and box. Each side independently locates its bone-transition pick (most-lateral root-bone vertex on its half), then both rows are snapped onto the average of the two picks' Y coordinates — so a PointDistance between them measures the seam-to-seam X-distance at one consistent height rather than a diagonal across slightly different Y values. Use for: underarm-to-underarm width measurement, wrist-to-wrist, ankle-to-ankle. Selects 1 vertex per row; the pair selects 2 at the same Y. Without a sibling, falls back to plain Bone Transition Left.")]
    BoneTransitionPairMinX = 30,
    [ShortLabel("Paired Bone Transition Right (joint-Y)")]
    [Description("Sibling of Paired Bone Transition Left — see that entry for the joint-Y mechanic. Selects 1 vertex per row; the pair selects 2.")]
    BoneTransitionPairMaxX = 31,

    // ---- Front-back (depth) pinch / bulge, measured along Z ----
    // Direct analogs of the *X waist-pinch / hip-bulge family, but the per-band thickness is
    // measured front-to-back along Z instead of left-to-right along X. Band slicing is still
    // along Y (thin horizontal bands). The model faces -Z, so "front" = smallest Z (Min Z) and
    // "back" = largest Z (Max Z). Use for depth landmarks: bicep bulge, belly depth, calf bulge.
    [ShortLabel("Depth-pinch Front (Min Z)")]
    [Description("Slices the box's vertical range into thin horizontal bands, finds the band where the body is thinnest front-to-back (smallest Z-depth), then picks that band's front-side vertex (smallest Z). (The model faces -Z, so smaller Z = front.) Use for: marking the front edge of the narrowest part of a limb segment on a body whose narrow point varies between presets. Selects 1 vertex. For honest front-to-back depth measurement, prefer the Paired variant — it guarantees the front and back picks come from the same horizontal band.")]
    PinchMinZ = 32,
    [ShortLabel("Depth-pinch Back (Max Z)")]
    [Description("Mirror of Depth-pinch Front: scans for the thinnest (front-to-back) horizontal band and picks that band's back-side vertex (largest Z). Selects 1 vertex. For front-to-back depth measurement, prefer the Paired variant.")]
    PinchMaxZ = 33,
    [ShortLabel("Depth-bulge Front (Min Z)")]
    [Description("Slices the box's vertical range into thin horizontal bands, finds the band where the body is thickest front-to-back (largest Z-depth), then picks that band's front-side vertex (smallest Z). (The model faces -Z, so smaller Z = front.) Use for: marking the front edge of the thickest part of a limb segment — bicep peak, belly, calf — on a body whose bulge height varies between presets. Selects 1 vertex. For honest front-to-back depth measurement, prefer the Paired variant.")]
    BulgeMinZ = 34,
    [ShortLabel("Depth-bulge Back (Max Z)")]
    [Description("Mirror of Depth-bulge Front: scans for the thickest (front-to-back) horizontal band and picks that band's back-side vertex (largest Z). Selects 1 vertex. For depth measurement, prefer the Paired variant.")]
    BulgeMaxZ = 35,
    [ShortLabel("Paired Depth-pinch Front")]
    [Description("Co-operates with a sibling row using 'Paired Depth-pinch Back' that shares the same Shape and box. The two rows together scan the box, find the single horizontal band where the body is thinnest front-to-back, and pick from THAT band — front row gets the front-side vertex (smallest Z), back row gets the back-side vertex (largest Z). The joint scan guarantees both picks come from the same height, so a PointDistance between them measures honest front-to-back depth rather than a diagonal across different heights. (The model faces -Z, so smaller Z = front.) Use for: front-to-back thickness landmarks. Selects 1 vertex per row; the pair selects 2 at the same Y. Without a sibling, falls back to plain Depth-pinch Front.")]
    PinchPairMinZ = 36,
    [ShortLabel("Paired Depth-pinch Back")]
    [Description("Sibling of Paired Depth-pinch Front — see that entry for the joint-band mechanic. Selects 1 vertex per row; the pair selects 2.")]
    PinchPairMaxZ = 37,
    [ShortLabel("Paired Depth-bulge Front")]
    [Description("Co-operates with a sibling row using 'Paired Depth-bulge Back' that shares the same Shape and box. The two rows together scan the box, find the single horizontal band where the body is thickest front-to-back, and pick from THAT band — front row gets the front-side vertex (smallest Z), back row gets the back-side vertex (largest Z). Guarantees honest front-to-back depth measurement. (The model faces -Z, so smaller Z = front.) Use for: bicep-bulge / belly-depth / calf-bulge landmarks. Selects 1 vertex per row; the pair selects 2. Without a sibling, falls back to plain Depth-bulge Front.")]
    BulgePairMinZ = 38,
    [ShortLabel("Paired Depth-bulge Back")]
    [Description("Sibling of Paired Depth-bulge Front — see that entry for the joint-band mechanic. Selects 1 vertex per row; the pair selects 2.")]
    BulgePairMaxZ = 39,
}

// SymmetryAxes and BoxCriterionSelection enums moved to
// CharacterViewer.Rendering/Abstractions/ClassifierEnums.cs (Phase B2d):
// VM_CharacterViewer's BB-pick UI state references them and the viewer
// no longer takes a SynthEBD dependency. The global using
// `<Using Include="CharacterViewer.Rendering" />` in SynthEBD.csproj
// keeps the call sites here resolvable without a per-file using directive.

/// <summary>
/// A user-named vertex handle referencing a single vertex inside a specific body shape mesh.
/// </summary>
[DebuggerDisplay("{Name} @ {ShapeName}[{VertexIndex}] ({Strategy})")]
public class NamedKeyVertex
{
    /// <summary>User-provided name (e.g. "LShoulder", "Waist_Front"). Unique within a profile.</summary>
    public string Name { get; set; } = "";

    /// <summary>Name of the shape mesh (e.g. "CBBE", "3BA") this vertex belongs to. Matches <see cref="GlMesh"/> shape naming.</summary>
    public string ShapeName { get; set; } = "";

    /// <summary>
    /// When <see cref="Strategy"/> = <see cref="KeyVertexStrategy.Explicit"/>, the literal vertex index.
    /// When Strategy = <see cref="KeyVertexStrategy.BoundingBox"/>, a cache of the last resolved index
    /// (updated each time the evaluator scans the box) — valid for marker display but recomputed per evaluation.
    /// When Strategy = <see cref="KeyVertexStrategy.Coordinate"/>, a non-authoritative match hint plus the
    /// last index the stored <see cref="CoordX"/>/<see cref="CoordY"/>/<see cref="CoordZ"/> position resolved
    /// to (the authoritative data is the position, never this index).
    /// </summary>
    public int VertexIndex { get; set; } = -1;

    /// <summary>Selection strategy. Defaults to Explicit so existing profiles load unchanged.</summary>
    public KeyVertexStrategy Strategy { get; set; } = KeyVertexStrategy.Explicit;

    /// <summary>Mesh-local AABB min corner. Only consulted when <see cref="Strategy"/> = BoundingBox.</summary>
    public float BoxMinX { get; set; }
    public float BoxMinY { get; set; }
    public float BoxMinZ { get; set; }

    /// <summary>Mesh-local AABB max corner. Only consulted when <see cref="Strategy"/> = BoundingBox.</summary>
    public float BoxMaxX { get; set; }
    public float BoxMaxY { get; set; }
    public float BoxMaxZ { get; set; }

    /// <summary>Which extremum to pick inside the box. Only consulted when <see cref="Strategy"/> = BoundingBox.</summary>
    public BoundingBoxCriterion Criterion { get; set; } = BoundingBoxCriterion.MaxX;

    /// <summary>Name of the <see cref="NamedRegion"/> whose member vertices form the candidate set.
    /// Only consulted when <see cref="Strategy"/> = <see cref="KeyVertexStrategy.Region"/>. Empty (the
    /// default, and what older JSON deserializes to) leaves a Region-strategy row unresolved.</summary>
    public string RegionRefName { get; set; } = "";

    /// <summary>The picked vertex's position in zeroed (sliders-0) space, captured at weight 0. Only
    /// consulted when <see cref="Strategy"/> = <see cref="KeyVertexStrategy.Coordinate"/>; resolved against the
    /// current zeroed mesh at evaluation time (a coinciding vertex, else the closest surface point; renumber-
    /// stable, like a <see cref="RegionVertexEdit"/> position). All-zero by default, so older JSON deserializes unchanged.</summary>
    public float CoordX { get; set; }
    public float CoordY { get; set; }
    public float CoordZ { get; set; }
}

/// <summary>
/// A user-named axis-aligned box region inside a specific body shape mesh, used as the input to a
/// <see cref="MeasurementKind.RegionVolume"/> measurement. The box is authored on the sliders-0
/// reference mesh; it selects a surface patch which is clipped to the box, capped along its open
/// boundary loop(s), and integrated to a volume per preset.
///
/// Mirrors the <see cref="KeyVertexStrategy.BoundingBox"/> design: <b>only the box is persisted.</b>
/// The resolved patch/loops/caps are session-derived (recomputed from box + mesh by
/// <c>RegionVolumeEvaluator.ResolveRegion</c>) and never stored, so the region tracks the same
/// anatomy across BodySlide presets and survives body-mod updates that renumber vertices.
/// </summary>
[DebuggerDisplay("{Name} @ {ShapeName} [{BoxMinX},{BoxMinY},{BoxMinZ}]-[{BoxMaxX},{BoxMaxY},{BoxMaxZ}] caps={ExpectedCapCount}")]
public class NamedRegion
{
    /// <summary>User-provided name (e.g. "chest_bump", "left_thigh"). Unique within a profile; referenced by <see cref="MeasurementDefinition.RegionRefName"/>.</summary>
    public string Name { get; set; } = "";

    /// <summary>Name of the shape mesh (e.g. "CBBE 3BA") this region belongs to. Matches <see cref="GlMesh"/> shape naming.</summary>
    public string ShapeName { get; set; } = "";

    /// <summary>Mesh-local AABB min corner (sliders-0 space).</summary>
    public float BoxMinX { get; set; }
    public float BoxMinY { get; set; }
    public float BoxMinZ { get; set; }

    /// <summary>Mesh-local AABB max corner (sliders-0 space).</summary>
    public float BoxMaxX { get; set; }
    public float BoxMaxY { get; set; }
    public float BoxMaxZ { get; set; }

    /// <summary>Rotation of the box about its own center, intrinsic Euler degrees (X then Y then Z).
    /// All-zero (the default) = an axis-aligned box that behaves identically to the no-rotation path.
    /// A rotation lets the cut plane align with a tilted feature (e.g. a chest wall not square to the
    /// body axes), so the FlatPlane cap stays perpendicular to the real protrusion direction. The box
    /// min/max are still the local half-extents; rotation is applied around <c>(min+max)/2</c>.</summary>
    public float RotX { get; set; }
    public float RotY { get; set; }
    public float RotZ { get; set; }

    /// <summary>
    /// Expected number of cap boundary loops the resolved patch must have (1 for a chest bump,
    /// 2 for a limb segment such as a thigh). Null = accept any valid count (1 or 2). Authoring
    /// rejects a box whose resolved loop count disagrees with a non-null value. A value above 2 opts
    /// the region into that many loops (e.g. 3 for a hip band cut at the waist and through both legs);
    /// each loop is capped separately, so the volume stays exact.
    /// </summary>
    public int? ExpectedCapCount { get; set; } = null;

    /// <summary>
    /// How the open boundary loop(s) are capped to close the volume, which determines what the
    /// measured volume <i>means</i>. <c>FlatPlane</c> = tissue protruding past a flat plane
    /// perpendicular to the auto-detected cut axis (a "salami cut" — flat lid, no scoop).
    /// <c>AnatomicalFan</c> = enclosed by the bump surface + a fan from the deformed ring's centroid
    /// (the lid follows the exact ring, so it can look scooped on a non-rigidly inflated bust).
    /// Stored as the enum's string name; defaults to FlatPlane (the "straight cut" most authors
    /// expect). <b>In</b> the measurement fingerprint — unlike the box-vs-defining-preset fields —
    /// because changing it changes the computed volume.
    /// </summary>
    public RegionVolumeEvaluator.RegionCapMode CapMode { get; set; } = RegionVolumeEvaluator.RegionCapMode.FlatPlane;

    /// <summary>
    /// Recordkeeping: the BodySlide preset that was loaded in the viewer when this region's box was
    /// authored, and the weight it was previewed at. The box itself is stored in sliders-0 space (so
    /// the baked patch tracks every preset), but knowing which preset the author framed it against
    /// lets them reload that exact context to re-edit. Purely informational — <b>excluded</b> from
    /// the measurement fingerprint (see <see cref="Classes_Core.Models.MeasurementCacheStore"/>'s
    /// AppendRegion) because it doesn't affect the resolved geometry or the computed volume. Empty /
    /// -1 when authored without a named preset (e.g. on a bare preview NPC).
    /// </summary>
    public string DefiningPresetLabel { get; set; } = "";
    public int DefiningWeight { get; set; } = -1;

    /// <summary>
    /// Hand-curated add/remove vertex edits layered on top of the box (Option B — "box + edit layer").
    /// Empty (the default, and what old JSON deserializes to) = a plain box that resolves exactly as
    /// before. Non-empty triggers "bake-on-first-edit": the patch is then resolved by the vertex-granular
    /// induced rule (box ∪ additive-edits \ subtractive-edits) instead of the smooth analytic clip.
    ///
    /// <para>Each edit is stored renumber-stably as a zeroed-space position (never a raw index — a
    /// body-mod reinstall renumbers indices but the mesh-local position survives), matched back to the
    /// current mesh by <c>RegionVolumeEvaluator.MatchVertexEdits</c> at resolve time. This is in the
    /// measurement fingerprint (a vertex edit changes the computed volume) but, like the box, is excluded
    /// from session-derived data.</para>
    /// </summary>
    public List<RegionVertexEdit> VertexEdits { get; set; } = new();
}

/// <summary>
/// One hand-curated add/remove vertex edit on a <see cref="NamedRegion"/>. Persisted as a zeroed-space
/// position (<see cref="X"/>/<see cref="Y"/>/<see cref="Z"/>) so it survives vertex renumbering, plus a
/// non-authoritative <see cref="IndexHint"/> that is validated by position and never trusted blindly.
/// <see cref="Additive"/> = true forces the matched vertex into the region (grows the patch past the
/// box); = false forces it out (an interior removal opens a hole). Mirrors the float-field style of the
/// box coordinates on <see cref="NamedRegion"/>.
/// </summary>
[DebuggerDisplay("{(Additive ? \"+\" : \"-\")} [{X},{Y},{Z}] hint={IndexHint}")]
public class RegionVertexEdit
{
    public float X { get; set; }
    public float Y { get; set; }
    public float Z { get; set; }

    /// <summary>true = additive (force into the region), false = subtractive (force out).</summary>
    public bool Additive { get; set; } = true;

    /// <summary>Last-resolved original vertex index. A performance hint only — re-validated against the
    /// stored position at resolve time, and silently re-searched if a renumber invalidated it. -1 = none.</summary>
    public int IndexHint { get; set; } = -1;
}

/// <summary>
/// Kinds of geometric measurement the evaluator supports.
/// </summary>
public enum MeasurementKind
{
    /// <summary>Euclidean distance between two key vertices (raw units). Always non-negative.</summary>
    PointDistance = 0,

    /// <summary>Scale-invariant ratio ||A-B|| / ||C-D||. Four vertex refs required.</summary>
    RatioDistance = 1,

    /// <summary>Distance between two key vertices projected onto a single world axis (raw units).
    /// Returns the absolute magnitude; use <see cref="SignedAxisDistance"/> when direction matters.</summary>
    AxisDistance = 2,

    /// <summary>Like <see cref="PointDistance"/> (3D Euclidean magnitude) but signed by the
    /// direction of <c>A.{Axis} - B.{Axis}</c> on the configured <see cref="MeasurementDefinition.Axis"/>.
    /// Positive when A is on the positive-axis side of B, negative when A is on the negative-axis side.
    /// Useful when the magnitude is what you care about but you need to disambiguate the direction
    /// (e.g. "is the navel forward of the sternum or behind it?").</summary>
    SignedPointDistance = 3,

    /// <summary>Signed projection on a single world axis: <c>A.{Axis} - B.{Axis}</c> (no abs).
    /// Use when discriminating "A is past B on this axis" from "B is past A on this axis" matters.
    /// Skyrim NIF convention: character faces -Z, so for a "navel forward of sternum" check on Z
    /// you want this kind, not <see cref="AxisDistance"/> (which collapses both directions).</summary>
    SignedAxisDistance = 4,

    /// <summary>Absolute enclosed volume (raw units³) of a body region. Reads a single
    /// <see cref="MeasurementDefinition.RegionRefName"/> (not <see cref="MeasurementDefinition.VertexRefNames"/>):
    /// the named <see cref="NamedRegion"/>'s box selects a surface patch on the sliders-0 mesh, which is
    /// clipped to the box, capped along its open boundary loop(s), and integrated per preset by
    /// <c>RegionVolumeEvaluator</c>. Designed for "fullness" discriminators (cup size) where a 2-point
    /// distance misclassifies long/narrow vs broad/flat geometry.</summary>
    RegionVolume = 5,
    /// <summary>Angle in degrees (0..180) between the direction of line A->B and the direction of line
    /// C->D. Four vertex refs, like <see cref="RatioDistance"/>. 0 = the lines point the same way,
    /// 180 = opposite. With B = C it is the turn at the shared point: A->B->D straight gives 0, and the
    /// value grows as the path bends (e.g. knee -> gluteal fold -> backmost glute point). Optionally
    /// viewed along one axis (<see cref="MeasurementDefinition.AngleViewAxis"/>): both lines are
    /// projected onto the plane perpendicular to it before measuring, e.g. X = the side view.</summary>
    Angle = 6,
    /// <summary>The value of one measurement divided by another: <see cref="MeasurementDefinition.MeasurementRefNames"/>
    /// [numerator, denominator], read by name after every other measurement for the preset is evaluated.
    /// Compares measurements no key-vertex pair can express directly, e.g. two region volumes
    /// (bust band / hip band). A ratio may read another ratio; a missing operand, a cycle or a near-zero
    /// denominator leaves it unresolved.</summary>
    MeasurementRatio = 7,
    /// <summary>Tape-measure circumference (raw units) of a body band. Reads a single
    /// <see cref="MeasurementDefinition.RegionRefName"/>, like <see cref="RegionVolume"/>, but only the region's
    /// member vertices: no cap loops, so the region need not close into a valid volume. The band is cut into
    /// horizontal slices (selected on the sliders-0 mesh, so they follow the body through every preset), each
    /// slice's girth is the perimeter of the convex hull of its deformed vertices seen from above (the path a
    /// tape takes, bridging the gap between the breasts or thighs), and <see cref="MeasurementDefinition.GirthAggregate"/>
    /// reduces the slices to one value: fullest bust or hips = Max, natural waist = Min.</summary>
    Girth = 8,
    /// <summary>A reading of the torso's front outline with the bust taken out (<see cref="TorsoTraceEvaluator"/>):
    /// the body is cut by a surface following the torso's own mid-depth, so the cut never reaches the bust.
    /// <see cref="MeasurementDefinition.TraceMetric"/> picks what is read: the stem window's flare or height (the
    /// visible torso side between the hip flare and where the bust starts hiding it) or the lat flare (waist width /
    /// torso width under the armpits). Reads <see cref="MeasurementDefinition.RegionRefName"/> = the bust region and
    /// four <see cref="MeasurementDefinition.VertexRefNames"/>: three sternum key vertices (the line a bust vertex must
    /// be in front of), then the widest-chest point (its height is the stem window top when the bust covers nothing).
    /// Needs the mesh's triangles.</summary>
    TorsoTrace = 9,
    /// <summary>A reading of the front contour along the body's centre line, seen from the side
    /// (<see cref="MidlineProfileEvaluator"/>). Reads <see cref="MeasurementDefinition.RegionRefName"/> = a thin
    /// centre-line strip of the front skin, selected on the sliders-0 mesh so the same skin is read on every preset
    /// (a min-Z trace of the plain centre line would follow cleavage once a bust closes over it), and one
    /// <see cref="MeasurementDefinition.VertexRefNames"/> entry: the navel for <see cref="MidlineProfileMetric.LowerBellyBulge"/>
    /// and <see cref="MidlineProfileMetric.LowerBellySignedBulge"/>,
    /// the reference point for <see cref="MidlineProfileMetric.BellyLead"/> (none for <see cref="MidlineProfileMetric.BellyDepth"/>,
    /// <see cref="MidlineProfileMetric.BellySagitta"/> or <see cref="MidlineProfileMetric.BellyCrease"/>).
    /// <see cref="MeasurementDefinition.ProfileMetric"/> picks what is read.</summary>
    MidlineProfile = 10,
}

/// <summary>What a <see cref="MeasurementKind.MidlineProfile"/> measurement reads from the centre-line front contour.</summary>
public enum MidlineProfileMetric
{
    /// <summary>How far (raw units) the contour comes forward past the straight line from the strip's bottom
    /// (the mons) to the navel's height: the bulge of the lower belly, the part that reads as a paunch.</summary>
    LowerBellyBulge = 0,
    /// <summary>Front-to-back depth (raw units) of the torso at the strip's most forward point: from that point back
    /// to the torso's back outline at the same height.</summary>
    BellyDepth = 1,
    /// <summary>How far (raw units) the contour's most forward point sits in front of key vertex A, e.g. the upper
    /// sternum: whether the belly sticks out compared with the body's own chest wall rather than on a big frame.</summary>
    BellyLead = 2,
    /// <summary>How far (raw units) the contour comes forward past the straight line from the strip's bottom (the
    /// mons) to its top (the sternum base): the bulge of the whole belly, however it is spread above and below the
    /// navel.</summary>
    BellySagitta = 3,
    /// <summary>How far (raw units) the contour dips back behind the straight line from its most forward point to the
    /// strip's top: the step above a lower-belly pad, near zero when the belly is one smooth bulge.</summary>
    BellyCrease = 4,
    /// <summary>The <see cref="LowerBellyBulge"/> reading with its sign kept (raw units): how far the contour comes
    /// forward past the straight line from the strip's bottom (the mons) to the navel's height, or, when it caves in
    /// behind that line further than it comes out, how far it caves in, as a negative number. Above zero means there is
    /// a lower belly at all.</summary>
    LowerBellySignedBulge = 5,
}

/// <summary>What a <see cref="MeasurementKind.TorsoTrace"/> measurement reads from the torso trace.</summary>
public enum TorsoTraceMetric
{
    /// <summary>Widest / narrowest torso width inside the stem window (1 = a straight stem; higher = the sides taper
    /// in from the lats).</summary>
    StemWindowFlare = 0,
    /// <summary>Height (raw units) of the stem window: how much torso side shows between the hip flare and the bust.</summary>
    StemWindowLength = 1,
    /// <summary>Narrowest waist width / torso width just under the armpits (lower = more lat flare: an hourglass
    /// profile).</summary>
    LatFlare = 2,
}

/// <summary>How a <see cref="MeasurementKind.Girth"/> measurement reduces its per-slice girths to one value.</summary>
public enum GirthAggregate
{
    /// <summary>The largest slice: the fullest level, e.g. bust or hips.</summary>
    Max = 0,
    /// <summary>The smallest slice: the narrowest level, e.g. the natural waist.</summary>
    Min = 1,
    /// <summary>The average over all slices.</summary>
    Mean = 2,
}

/// <summary>World axis selector for <see cref="MeasurementKind.AxisDistance"/>.</summary>
public enum MeasurementAxis
{
    X = 0,
    Y = 1,
    Z = 2,
}

/// <summary>
/// A single named measurement. Value is always a scalar float; callers look it up by Name.
/// </summary>
[DebuggerDisplay("{Name} ({Kind})")]
public class MeasurementDefinition
{
    /// <summary>Unique name within the profile; referenced by <see cref="MeasurementCondition.MeasurementName"/>.</summary>
    public string Name { get; set; } = "";

    public MeasurementKind Kind { get; set; } = MeasurementKind.PointDistance;

    /// <summary>
    /// Names of the key vertices this measurement reads, in definition order.
    /// Point/Axis: two entries [A, B]. Ratio: four entries [A, B, C, D] for ||A-B||/||C-D||.
    /// Not used by <see cref="MeasurementKind.RegionVolume"/> (which reads <see cref="RegionRefName"/> instead).
    /// </summary>
    public List<string> VertexRefNames { get; set; } = new();

    /// <summary>
    /// Only consulted when <see cref="Kind"/> is <see cref="MeasurementKind.RegionVolume"/>,
    /// <see cref="MeasurementKind.Girth"/> or <see cref="MeasurementKind.TorsoTrace"/>: the name of the
    /// <see cref="NamedRegion"/> whose box defines the volume to integrate, the band to measure around, or (TorsoTrace)
    /// the bust. Empty for all other kinds.
    /// </summary>
    public string RegionRefName { get; set; } = "";

    /// <summary>Only consulted when <see cref="Kind"/> is <see cref="MeasurementKind.TorsoTrace"/>: what is read
    /// from the torso trace.</summary>
    public TorsoTraceMetric TraceMetric { get; set; } = TorsoTraceMetric.StemWindowFlare;

    /// <summary>Only consulted when <see cref="Kind"/> is <see cref="MeasurementKind.MidlineProfile"/>: what is read
    /// from the centre-line front contour.</summary>
    public MidlineProfileMetric ProfileMetric { get; set; } = MidlineProfileMetric.LowerBellyBulge;

    /// <summary>Only consulted when <see cref="Kind"/> is <see cref="MeasurementKind.Girth"/>: how the
    /// per-slice girths are reduced to one value.</summary>
    public GirthAggregate GirthAggregate { get; set; } = GirthAggregate.Max;

    /// <summary>Only consulted when <see cref="Kind"/> is <see cref="MeasurementKind.Girth"/>: the vertical
    /// spacing (raw units, on the sliders-0 mesh) between the band's slices. Values below 0.1 are clamped.</summary>
    public float GirthStep { get; set; } = 1.0f;

    /// <summary>Consulted when <see cref="Kind"/> is <see cref="MeasurementKind.AxisDistance"/>,
    /// <see cref="MeasurementKind.SignedAxisDistance"/>, or <see cref="MeasurementKind.SignedPointDistance"/>
    /// (the signed kinds use this axis to determine the sign).</summary>
    public MeasurementAxis Axis { get; set; } = MeasurementAxis.X;

    /// <summary>
    /// Only consulted when <see cref="Kind"/> is <see cref="MeasurementKind.RatioDistance"/>. Selects how
    /// the numerator pair (A, B) is reduced to a scalar: an axis projection (X/Y/Z) or full 3D length.
    /// Null = legacy 3D Euclidean, so existing profiles deserialize unchanged.
    /// </summary>
    public MeasurementAxis? NumeratorAxis { get; set; } = null;

    /// <summary>
    /// Only consulted when <see cref="Kind"/> is <see cref="MeasurementKind.RatioDistance"/>. Selects how
    /// the denominator pair (C, D) is reduced to a scalar. Null = legacy 3D Euclidean.
    /// </summary>
    public MeasurementAxis? DenominatorAxis { get; set; } = null;

    /// <summary>
    /// Only consulted when <see cref="Kind"/> is <see cref="MeasurementKind.Angle"/>: the axis the angle is
    /// viewed along. Both lines are projected onto the plane perpendicular to it (X = side view, Y = top
    /// view, Z = front view) before the angle is taken. Null = the full 3D angle.
    /// </summary>
    public MeasurementAxis? AngleViewAxis { get; set; } = null;

    /// <summary>
    /// Only consulted when <see cref="Kind"/> is <see cref="MeasurementKind.MeasurementRatio"/>: the names of the
    /// two measurements it divides, [numerator, denominator]. Empty for every other kind.
    /// </summary>
    public List<string> MeasurementRefNames { get; set; } = new();

    /// <summary>When false the measurement is kept as a definition but never written to the measurement cache
    /// (each one costs cache disk space across every preset and weight), and no rule can read it. Normally it is
    /// not evaluated either. Exception: a disabled row that an enabled <see cref="MeasurementKind.MeasurementRatio"/>
    /// reads is still evaluated, on the fly, so the ratio can be computed; only the ratio's value is cached -- see
    /// <see cref="MeasurementMath.ActiveMeasurementNames"/> / <see cref="MeasurementMath.CachedMeasurementNames"/>.
    /// This lets ratio operands stay as readable named rows without costing cache space. Not part of the cache fingerprint, so
    /// toggling it never invalidates other cached values. Defaults to true so existing profiles load
    /// unchanged.</summary>
    public bool Enabled { get; set; } = true;
}

/// <summary>Threshold comparator applied between a measurement value and a constant.</summary>
public enum MeasurementComparator
{
    LessThan = 0,
    LessThanOrEqual = 1,
    GreaterThan = 2,
    GreaterThanOrEqual = 3,
    EqualTo = 4,
    NotEqualTo = 5,
}

/// <summary>Gender filter for a <see cref="MeasurementRule"/>. Distinct from Mutagen's
/// <c>Gender</c> enum because that one has no "either" value — every Mutagen.Gender is
/// Male or Female. <see cref="Either"/> is the safe default that preserves pre-feature
/// behavior: an Either-tagged rule fires regardless of the preset's gender.
/// <para>Male-only and Female-only rules fire only when the evaluator is told the preset's
/// gender. Call sites that don't know the gender (e.g. the live BodySlide preview when
/// the placeholder hasn't been routed through a gendered list yet) pass <c>null</c>, which
/// is treated as Either-only — neither Male nor Female rules will fire in that case.</para></summary>
public enum RuleGender
{
    Either = 0,
    Male = 1,
    Female = 2,
}

/// <summary>Which side of the predicate vocabulary a <see cref="MeasurementCondition"/> uses.
/// <see cref="Measurement"/> (default) is the classical <c>measurement [comparator] value</c>
/// test; <see cref="DescriptorRef"/> is an aggregator-style "did another rule's descriptor
/// already fire on this evaluation?" test, allowing one rule to derive its output from the
/// match-set of other rules (e.g. an ExtremeShape:Any aggregator built from ExtremeShape:Chest
/// OR ExtremeShape:Butt OR ExtremeShape:Waist). Mixing both kinds inside a single AND group is
/// permitted — the engine just AND-s the booleans either way.</summary>
public enum MeasurementConditionKind
{
    /// <summary>Default: the condition compares a measurement value against a threshold.</summary>
    Measurement = 0,
    /// <summary>The condition tests whether a specific (Category, Value) descriptor was
    /// produced by some other rule earlier in the topological evaluation order. Reads
    /// <see cref="MeasurementCondition.RefCategory"/>, <see cref="MeasurementCondition.RefValue"/>,
    /// and <see cref="MeasurementCondition.Negate"/>; ignores
    /// <see cref="MeasurementCondition.MeasurementName"/>,
    /// <see cref="MeasurementCondition.Comparator"/>, and
    /// <see cref="MeasurementCondition.Value"/>.</summary>
    DescriptorRef = 1,
    /// <summary>The condition compares one of the evaluated preset's BodySlide slider values
    /// against a threshold. Reads <see cref="MeasurementCondition.SliderName"/>,
    /// <see cref="MeasurementCondition.SliderType"/>, <see cref="MeasurementCondition.Comparator"/>
    /// and <see cref="MeasurementCondition.Value"/>. Needs no mesh or measurement cache -- only the
    /// preset's slider values and the evaluated weight (see <see cref="SliderSample"/>).</summary>
    Slider = 2,
}

/// <summary>The slider values a <see cref="MeasurementConditionKind.Slider"/> condition reads: the
/// evaluated preset's authored sliders and the NPC weight being evaluated (which an
/// <see cref="BodySliderType.Interpolated"/> condition blends at). Passed alongside the measurement
/// values to every rule-evaluation entry point; null means "no preset context", and every Slider
/// condition then fails.</summary>
public sealed class SliderSample
{
    public SliderSample(IReadOnlyDictionary<string, BodySlideSlider>? values, int weight)
    {
        Values = values;
        Weight = weight;
    }

    /// <summary>The preset's sliders keyed by slider name (<see cref="BodySlideSetting.SliderValues"/>).</summary>
    public IReadOnlyDictionary<string, BodySlideSlider>? Values { get; }

    /// <summary>NPC weight (0-100) the evaluation is for.</summary>
    public int Weight { get; }

    /// <summary>Sample for <paramref name="preset"/> at <paramref name="weight"/>; null when there is no preset.</summary>
    public static SliderSample? For(BodySlideSetting? preset, int weight)
        => preset?.SliderValues == null ? null : new SliderSample(preset.SliderValues, weight);
}

/// <summary>
/// A single predicate condition. Defaults to a <see cref="MeasurementConditionKind.Measurement"/>
/// threshold test (<c>measurement [comparator] value</c>); when <see cref="Kind"/> is
/// <see cref="MeasurementConditionKind.DescriptorRef"/> the condition instead tests whether
/// another rule has already produced descriptor (<see cref="RefCategory"/>, <see cref="RefValue"/>),
/// optionally negated via <see cref="Negate"/>.
/// </summary>
[DebuggerDisplay("{Kind}: {MeasurementName} {Comparator} {Value} | ref={RefCategory}:{RefValue} neg={Negate}")]
public class MeasurementCondition
{
    /// <summary>Selects which fields are read at evaluation time. Defaults to
    /// <see cref="MeasurementConditionKind.Measurement"/> so existing JSON deserializes
    /// without migration — the old measurement-only schema becomes the default kind.</summary>
    public MeasurementConditionKind Kind { get; set; } = MeasurementConditionKind.Measurement;

    // --- Measurement-kind fields ---
    public string MeasurementName { get; set; } = "";
    public MeasurementComparator Comparator { get; set; } = MeasurementComparator.GreaterThan;
    public float Value { get; set; } = 0f;

    // --- DescriptorRef-kind fields ---
    /// <summary>When <see cref="Kind"/> = <see cref="MeasurementConditionKind.DescriptorRef"/>,
    /// the descriptor Category this condition references. Ignored otherwise.</summary>
    public string RefCategory { get; set; } = "";

    /// <summary>When <see cref="Kind"/> = <see cref="MeasurementConditionKind.DescriptorRef"/>,
    /// the descriptor Value this condition references. Ignored otherwise.</summary>
    public string RefValue { get; set; } = "";

    /// <summary>When <see cref="Kind"/> = <see cref="MeasurementConditionKind.DescriptorRef"/>
    /// and <see cref="Negate"/> is true, the condition matches when the referenced descriptor
    /// is <em>absent</em> from the current match set (the "exclude" flavor). Defaults to false:
    /// match when the descriptor is present. Ignored for <see cref="MeasurementConditionKind.Measurement"/>.</summary>
    public bool Negate { get; set; } = false;

    // --- Slider-kind fields (Comparator and Value are shared with the Measurement kind) ---
    /// <summary>When <see cref="Kind"/> = <see cref="MeasurementConditionKind.Slider"/>, the BodySlide
    /// slider this condition tests. Ignored otherwise.</summary>
    public string SliderName { get; set; } = "";

    /// <summary>When <see cref="Kind"/> = <see cref="MeasurementConditionKind.Slider"/>, which of the
    /// slider's values is tested: the authored Small (weight 0) or Big (weight 100) value, Either of
    /// them, or the value Interpolated at the evaluated weight. Ignored otherwise.</summary>
    public BodySliderType SliderType { get; set; } = BodySliderType.Interpolated;
}

/// <summary>
/// AND-gated bundle of <see cref="MeasurementCondition"/>s. All conditions in the bundle must
/// evaluate true for the bundle to match.
/// </summary>
public class AndGatedMeasurementGroup
{
    public List<MeasurementCondition> ConditionsANDlogic { get; set; } = new();

    /// <summary>When true the evaluator skips this OR-branch entirely (treated as if the
    /// group weren't present). Lets the user mute a branch during iteration without losing
    /// the conditions — re-enabling restores the original behavior on the next evaluation.
    /// Defaults to false so existing rules + hand-edited JSON keep firing every branch.
    /// Round-trips through JSON via System.Text.Json so saved profiles preserve the toggle
    /// across sessions; the VM mirror lives on <see cref="VM_AndGatedMeasurementGroup.IsDisabled"/>.</summary>
    public bool IsDisabled { get; set; } = false;

    /// <summary>Free-text note on what this OR-branch catches and why it exists. Documentation only:
    /// never read by the evaluator, the rule signature, or the cache fingerprints.</summary>
    public string Description { get; set; } = "";
}

/// <summary>
/// A classifier rule in disjunctive normal form (OR of ANDs), mirroring the slider rule shape
/// used by <see cref="SliderClassificationRulesByBodyType"/>. When any group matches, the rule
/// emits <see cref="Descriptor"/> as a Classifier-sourced annotation for the evaluated weight slot.
/// </summary>
[DebuggerDisplay("{Descriptor.Category}:{Descriptor.Value} ({GroupsORlogic.Count} group(s))")]
public class MeasurementRule
{
    /// <summary>Stable identifier -- lets the UI preserve selection across rule reorders and name edits.</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>The descriptor this rule produces when its predicate matches.</summary>
    public BodyShapeDescriptor.LabelSignature Descriptor { get; set; } = new();

    /// <summary>OR of AND-gated groups. Empty list = rule never matches (treated as disabled).</summary>
    public List<AndGatedMeasurementGroup> GroupsORlogic { get; set; } = new();

    /// <summary>
    /// True when this rule was produced by the "Label-then-suggest" helper and has not yet been
    /// reviewed/edited by the user. Suggestions are never applied automatically -- the evaluator
    /// skips rules with <see cref="IsDraft"/> = true until the user promotes them.
    /// </summary>
    public bool IsDraft { get; set; } = false;

    /// <summary>Gender filter — defaults to <see cref="RuleGender.Either"/> so existing rules
    /// keep firing for both genders on deserialize. Set to Male or Female to scope a rule to
    /// one side of the BodySlide split (e.g. a "Powerful" variant that accepts chubby builds
    /// for males but not females, since body-shape measurements don't carry texture-driven
    /// muscle/fat signal).</summary>
    public RuleGender Gender { get; set; } = RuleGender.Either;

    /// <summary>Free-text note on what the rule's whole predicate (the OR of its groups) captures.
    /// Documentation only: never read by the evaluator, the rule signature, or the cache fingerprints.</summary>
    public string Description { get; set; } = "";
}

/// <summary>
/// One draft annotation in the Label-then-suggest workflow: the full set of descriptor
/// signatures the user has tagged onto a single (preset, gender, weight) slice. Persisted on
/// the profile as draft state -- used as training input for the Suggest Measurements and
/// Suggest Rules algorithms, never consumed by the evaluator.
/// </summary>
[DebuggerDisplay("{PresetLabel}[{Weight}] -> {Descriptors.Count} descriptors")]
public class PresetAnnotation
{
    /// <summary>Body type the annotation was made under (the owning profile's
    /// <see cref="BodyTypeProfile.BodyTypeName"/>). Lets the flat
    /// <see cref="Settings_OBody.PresetAnnotations"/> list re-attach each entry to the right profile
    /// regardless of which rule file is active for that body type.</summary>
    public string BodyTypeName { get; set; } = "";

    /// <summary>BodySlide preset identifier. Uses <see cref="BodySlideSetting.Label"/> -- the same
    /// stable human-readable key used elsewhere in the editor. If the preset is renamed the
    /// annotation becomes orphaned and the suggest passes skip it.</summary>
    public string PresetLabel { get; set; } = "";

    /// <summary>Gender of the preset (presets are split into male/female lists).</summary>
    public Gender PresetGender { get; set; } = Gender.Female;

    /// <summary>Weight slot (0-100) at which the annotation was captured. The viewer interpolates
    /// between the preset's authored weight extremes when computing measurements at this slot.</summary>
    public int Weight { get; set; } = 50;

    /// <summary>Descriptor signatures the user has assigned to this (preset, weight) slice. A
    /// preset can carry multiple descriptors (e.g. BodyShape=Athletic + Tone=Toned); each one
    /// participates in its own per-Category training group during Suggest Measurements.</summary>
    public List<BodyShapeDescriptor.LabelSignature> Descriptors { get; set; } = new();

    /// <summary>
    /// Other preset labels whose measurements at this weight are identical to this one's, as
    /// detected by <see cref="AnnotationQueueOrdering.MeasurementSignature"/> when the annotation
    /// queue served this slice. Empty when the slice had no aliases or was annotated by hand
    /// outside the queue.
    /// <para>The corpus carries many byte-identical re-uploads under different names (SSBBW2 and
    /// "S4rMs' (ThickXXX) SSBBW2" are the same body). The queue serves one representative and
    /// writes the verdict to every member, so each member also records its siblings here. That is
    /// what lets offline analysis collapse an alias family back to a single observation instead of
    /// counting the same body two or three times -- a fit weighted by how often a shape happens to
    /// have been re-uploaded is not a fit on the user's judgment.</para>
    /// </summary>
    public List<string> AliasLabels { get; set; } = new();
}

/// <summary>Algorithm used by the Suggest Measurements pass to score how well each measurement
/// discriminates between annotated descriptor-value groups within a Category.</summary>
public enum MeasurementSelectionAlgorithm
{
    /// <summary>One-way ANOVA F-statistic. Default. Handles >=2 groups per Category; ranks
    /// measurements by between-group variance over within-group variance.</summary>
    Anova = 0,

    /// <summary>Cohen's d (|mean1 - mean2| / pooled std). Pairwise; for Categories with >2
    /// values, the largest pairwise d across all value pairs is reported.</summary>
    CohenD = 1,

    /// <summary>Information gain from a best single-threshold split. Picks the threshold that
    /// maximises entropy reduction over the descriptor-value labels.</summary>
    InformationGain = 2,
}

/// <summary>Algorithm used by the Suggest Rules pass to turn a locked-in set of discriminating
/// measurements into draft <see cref="MeasurementRule"/>s with concrete thresholds.</summary>
public enum RuleSynthesisAlgorithm
{
    /// <summary>For each (Category, Value) target, pick the threshold per measurement that
    /// maximises Youden's J (TPR - FPR) treating annotations matching the target as positives.
    /// Default. Yields one rule per (target, measurement) pair, OR-combined into the final rule.</summary>
    OptimalThresholdPerValue = 0,

    /// <summary>Legacy median-split: threshold halfway between positive and negative group
    /// medians, comparator chosen to favour positives. One rule per (target, measurement) pair.</summary>
    MedianSplit = 1,

    /// <summary>Single-split decision stump per (Category, Value) target: chooses the (measurement,
    /// threshold) combination that minimises Gini impurity over the positive/negative labels.
    /// Yields one rule per target rather than one per measurement.</summary>
    DecisionStump = 2,
}

/// <summary>
/// Persisted preferences for the Label-then-suggest UI on a <see cref="BodyTypeProfile"/>.
/// Scoped per body type because column visibility is per-measurement-set and weight-slot needs vary
/// by body type / authoring task; persisted in <see cref="Settings_OBody.AnnotatorPrefsByBodyType"/>
/// rather than in the shareable rule file.
/// </summary>
public class AnnotatorPreferences
{
    /// <summary>Weight slots to enumerate in the annotation table, one row per (preset, slot).
    /// Defaults to [0, 25, 50, 75, 100]. Values are clamped to [0, 100] at scan time.</summary>
    public List<int> WeightSlots { get; set; } = new() { 0, 25, 50, 75, 100 };

    /// <summary>Names of <see cref="MeasurementDefinition"/>s that should be visible as columns
    /// in the annotation table. Empty list = show every measurement (default for new profiles).
    /// Names that no longer resolve to a measurement are silently ignored.</summary>
    public List<string> VisibleMeasurementColumns { get; set; } = new();

    /// <summary>Default algorithm used by the Suggest Measurements panel. The user can switch
    /// at runtime; switching updates this value so the choice survives across sessions.</summary>
    public MeasurementSelectionAlgorithm SelectionAlgorithm { get; set; } = MeasurementSelectionAlgorithm.Anova;

    /// <summary>Default algorithm used by the Suggest Rules panel. Same persistence semantics
    /// as <see cref="SelectionAlgorithm"/>.</summary>
    public RuleSynthesisAlgorithm SynthesisAlgorithm { get; set; } = RuleSynthesisAlgorithm.OptimalThresholdPerValue;

    // ---------- Annotation queue (Label-then-suggest auto-advance) ----------

    /// <summary>Descriptor Category the annotation queue serves slices for (e.g. "Belly"). Empty
    /// until the user picks one. Persisted so resuming a labelling session doesn't start by
    /// re-choosing what was being labelled.</summary>
    public string QueueTargetCategory { get; set; } = "";

    /// <summary>Sampling policy the queue orders candidates with.</summary>
    public AnnotationQueuePolicy QueuePolicy { get; set; } = AnnotationQueuePolicy.Spread;

    /// <summary>Measurement <see cref="AnnotationQueuePolicy.Spread"/> stratifies over. Empty means
    /// "let the queue pick", which falls back to the first measurement the target Category's rules
    /// reference, then to the profile's first measurement.</summary>
    public string QueueSpreadMeasurement { get; set; } = "";

    /// <summary>Quantile bins for <see cref="AnnotationQueuePolicy.Spread"/>.</summary>
    public int QueueBinCount { get; set; } = AnnotationQueueOrdering.DefaultBinCount;

    /// <summary>Share of served slices drawn uniformly at random even under Spread / Uncertainty.
    /// <para>Defaults to 0.25 and is deliberately awkward to zero out (the UI warns). A rule fitted
    /// only on boundary-sampled verdicts scored 66/70 in-sample and 8/14 on a random draw
    /// (decision <c>D25</c>); the random share is the only part of a labelling session that can
    /// estimate a real error rate.</para></summary>
    public double QueueRandomFraction { get; set; } = AnnotationQueueOrdering.DefaultRandomFraction;

    /// <summary>Seed for every random decision the queue makes. Surfaced in the UI so a sample is
    /// reproducible and can be quoted in the tracker alongside the verdicts it produced.</summary>
    public int QueueSeed { get; set; } = 1;

    /// <summary>True to serve slices the target Category has already been annotated on (re-judging
    /// mode). Defaults to false: the queue skips what is already labelled.</summary>
    public bool QueueIncludeAnnotated { get; set; } = false;

    /// <summary>True to collapse slices with identical measurements into one served representative,
    /// propagating the verdict to every member. Defaults to true.</summary>
    public bool QueueDedupeAliases { get; set; } = true;

    /// <summary>True to keep runs of the same (gender, weight) together within the policy's order.
    /// <para>The preview NPC is chosen per weight slot, and <c>VM_CharacterViewer.LoadAsync</c>
    /// short-circuits when the same NPC is already loaded -- so advancing within a weight run costs
    /// one mesh deformation while crossing a weight boundary costs a full NIF parse and texture
    /// decode. Grouping is applied <i>within</i> the policy's ordering, so which slices get served
    /// is unchanged; only the order they are visited in moves. Defaults to true.</para></summary>
    public bool QueueWeightCoherent { get; set; } = true;

    /// <summary>True to prewarm the next queued slice's preview NPC on a background thread while
    /// the user decides on the current one. Defaults to true; turn it off if background asset
    /// parsing competes with something else for I/O.</summary>
    public bool QueuePrefetch { get; set; } = true;

    /// <summary>Path of the worklist file last loaded for <see cref="AnnotationQueuePolicy.List"/>
    /// mode, re-read on the next Build Queue so resuming a review session does not start with a
    /// re-load. Empty when no list is loaded or the list was pasted rather than opened from disk
    /// (a paste has no file to come back to). A path that no longer resolves is ignored silently --
    /// the queue then reports "no worklist loaded" rather than interrupting with a dialog.</summary>
    public string QueueCaseListPath { get; set; } = "";

    /// <summary>List policy: judge cache currency -- and scan, when Build Queue or the Panel needs
    /// values -- for the worklist's slices only, so a worklist can be served (and a newly added
    /// measurement tried on it) while presets outside it are still stale. Defaults to false.</summary>
    public bool QueueScanWorklistOnly { get; set; }
}

/// <summary>
/// Pure-math helpers for evaluating <see cref="MeasurementDefinition"/>s and
/// <see cref="MeasurementCondition"/>s. Phase 4's editor uses these for the live readout
/// column; Phase 5's <c>BodySlideMeasurementEvaluator</c> uses them in the classifier pipeline.
/// </summary>
public static class MeasurementMath
{
    /// <summary>Vertex lookup: returns the local-space position of a (shape, index) pair, or null when missing.</summary>
    public delegate OpenTK.Mathematics.Vector3? VertexLookup(string shapeName, int vertexIndex);

    /// <summary>Full-shape positions lookup: returns every vertex position for a shape, or null when the
    /// shape isn't loaded. Needed to resolve <see cref="KeyVertexStrategy.BoundingBox"/> entries — the
    /// per-index <see cref="VertexLookup"/> can't scan an AABB on its own.</summary>
    public delegate OpenTK.Mathematics.Vector3[]? ShapePositionsLookup(string shapeName);

    /// <summary>Per-shape bone-info lookup, paired with <see cref="ShapePositionsLookup"/>. Returns the
    /// per-vertex bone indices and weights (4 entries each, flat-packed: <c>boneIndices[vi*4+k]</c> is the
    /// k-th bone for vertex vi with weight <c>boneWeights[vi*4+k]</c>) for the shape, or <c>(null, null)</c>
    /// when the shape is unskinned / not loaded. Consulted only by <see cref="BoundingBoxCriterion.BoneTransitionMinX"/>
    /// and <see cref="BoundingBoxCriterion.BoneTransitionMaxX"/>; everything else ignores it.</summary>
    public delegate (int[]? BoneIndices, float[]? BoneWeights) ShapeBoneInfoLookup(string shapeName);

    /// <summary>
    /// Evaluates a measurement against a vertex lookup. Returns false when any required vertex
    /// is missing (orphaned reference, shape not loaded), denominator is near zero (ratio), or
    /// the definition is malformed (wrong vertex-ref count for its kind).
    /// <paramref name="shapeLookup"/> is only consulted for <see cref="KeyVertexStrategy.BoundingBox"/>
    /// entries; pass null when only Explicit vertices are in play.
    /// </summary>
    public static bool TryEvaluate(MeasurementDefinition def, IReadOnlyDictionary<string, NamedKeyVertex> keyVertsByName, VertexLookup lookup, out float value)
        => TryEvaluate(def, keyVertsByName, lookup, null, null, out value);

    public static bool TryEvaluate(MeasurementDefinition def, IReadOnlyDictionary<string, NamedKeyVertex> keyVertsByName, VertexLookup lookup, ShapePositionsLookup? shapeLookup, out float value)
        => TryEvaluate(def, keyVertsByName, lookup, shapeLookup, null, out value);

    public static bool TryEvaluate(MeasurementDefinition def, IReadOnlyDictionary<string, NamedKeyVertex> keyVertsByName, VertexLookup lookup, ShapePositionsLookup? shapeLookup, ShapeBoneInfoLookup? boneLookup, out float value)
        => TryEvaluate(def, keyVertsByName, lookup, shapeLookup, boneLookup, null, out value);

    /// <param name="resolvedRegions">Regions resolved against the zeroed reference mesh, keyed by name.
    /// Only consulted for <see cref="KeyVertexStrategy.Region"/> key vertices (to obtain their member
    /// vertex set); pass null when no Region-strategy rows are in play.</param>
    public static bool TryEvaluate(MeasurementDefinition def, IReadOnlyDictionary<string, NamedKeyVertex> keyVertsByName, VertexLookup lookup, ShapePositionsLookup? shapeLookup, ShapeBoneInfoLookup? boneLookup, IReadOnlyDictionary<string, RegionVolumeEvaluator.ResolvedRegion>? resolvedRegions, out float value)
        => TryEvaluate(def, keyVertsByName, lookup, shapeLookup, boneLookup, resolvedRegions, null, out value);

    /// <param name="zeroedShapeLookup">Per-shape zeroed (sliders-0, weight-0) positions. Consulted only by
    /// <see cref="KeyVertexStrategy.Coordinate"/> key vertices, which match their stored position to the
    /// nearest current zeroed vertex (this overload has no triangles, so no surface point). Pass null when no Coordinate rows are in play — such a row then
    /// degrades to its cached <see cref="NamedKeyVertex.VertexIndex"/>, like Explicit.</param>
    public static bool TryEvaluate(MeasurementDefinition def, IReadOnlyDictionary<string, NamedKeyVertex> keyVertsByName, VertexLookup lookup, ShapePositionsLookup? shapeLookup, ShapeBoneInfoLookup? boneLookup, IReadOnlyDictionary<string, RegionVolumeEvaluator.ResolvedRegion>? resolvedRegions, ShapePositionsLookup? zeroedShapeLookup, out float value)
        => TryEvaluate(def, keyVertsByName, lookup, shapeLookup, boneLookup, resolvedRegions, zeroedShapeLookup, null, out value);

    /// <param name="indicesLookup">Per-shape triangle index buffer. With it (and <paramref name="zeroedShapeLookup"/>)
    /// a <see cref="KeyVertexStrategy.Coordinate"/> key vertex resolves to the closest point on the zeroed
    /// surface rather than the nearest vertex (see <see cref="ResolveCoordinateAnchor"/>). Null = nearest vertex.</param>
    public static bool TryEvaluate(MeasurementDefinition def, IReadOnlyDictionary<string, NamedKeyVertex> keyVertsByName, VertexLookup lookup, ShapePositionsLookup? shapeLookup, ShapeBoneInfoLookup? boneLookup, IReadOnlyDictionary<string, RegionVolumeEvaluator.ResolvedRegion>? resolvedRegions, ShapePositionsLookup? zeroedShapeLookup, Func<string, int[]?>? indicesLookup, out float value)
    {
        value = 0f;
        if (def == null || def.VertexRefNames == null || lookup == null) return false;

        // MeasurementRatio reads other measurements, not key vertices: callers evaluate it in their post-pass
        // (EvaluateMeasurementRatios); the region kinds go through TryEvaluateRegionMeasurement. Every kind
        // handled here reads at least the A / B pair, so never index past a shorter list even if
        // VertexRefCount reports fewer.
        if (def.Kind == MeasurementKind.MeasurementRatio || ReadsRegion(def.Kind)) return false;
        int needed = Math.Max(VertexRefCount(def.Kind), 2);
        if (def.VertexRefNames.Count < needed) return false;

        if (!TryResolve(def.VertexRefNames[0], keyVertsByName, lookup, shapeLookup, boneLookup, resolvedRegions, zeroedShapeLookup, indicesLookup, out var a)) return false;
        if (!TryResolve(def.VertexRefNames[1], keyVertsByName, lookup, shapeLookup, boneLookup, resolvedRegions, zeroedShapeLookup, indicesLookup, out var b)) return false;

        switch (def.Kind)
        {
            case MeasurementKind.PointDistance:
                value = (a - b).Length;
                return true;

            case MeasurementKind.AxisDistance:
                value = def.Axis switch
                {
                    MeasurementAxis.X => Math.Abs(a.X - b.X),
                    MeasurementAxis.Y => Math.Abs(a.Y - b.Y),
                    MeasurementAxis.Z => Math.Abs(a.Z - b.Z),
                    _ => 0f,
                };
                return true;

            case MeasurementKind.SignedAxisDistance:
                value = def.Axis switch
                {
                    MeasurementAxis.X => a.X - b.X,
                    MeasurementAxis.Y => a.Y - b.Y,
                    MeasurementAxis.Z => a.Z - b.Z,
                    _ => 0f,
                };
                return true;

            case MeasurementKind.SignedPointDistance:
                // 3D magnitude signed by direction along the configured axis. Zero-axis-diff
                // resolves to +length (treating "no separation on this axis" as the positive
                // side so the value stays determinate rather than collapsing to zero magnitude).
                {
                    float axisDelta = def.Axis switch
                    {
                        MeasurementAxis.X => a.X - b.X,
                        MeasurementAxis.Y => a.Y - b.Y,
                        MeasurementAxis.Z => a.Z - b.Z,
                        _ => 0f,
                    };
                    float magnitude = (a - b).Length;
                    value = axisDelta < 0f ? -magnitude : magnitude;
                }
                return true;

            case MeasurementKind.RatioDistance:
                if (!TryResolve(def.VertexRefNames[2], keyVertsByName, lookup, shapeLookup, boneLookup, resolvedRegions, zeroedShapeLookup, indicesLookup, out var c)) return false;
                if (!TryResolve(def.VertexRefNames[3], keyVertsByName, lookup, shapeLookup, boneLookup, resolvedRegions, zeroedShapeLookup, indicesLookup, out var d)) return false;
                float num = AxisOrLength(a - b, def.NumeratorAxis);
                float denom = AxisOrLength(c - d, def.DenominatorAxis);
                if (denom < 1e-6f) return false;
                value = num / denom;
                return true;

            case MeasurementKind.Angle:
                {
                    if (!TryResolve(def.VertexRefNames[2], keyVertsByName, lookup, shapeLookup, boneLookup, resolvedRegions, zeroedShapeLookup, indicesLookup, out var c2)) return false;
                    if (!TryResolve(def.VertexRefNames[3], keyVertsByName, lookup, shapeLookup, boneLookup, resolvedRegions, zeroedShapeLookup, indicesLookup, out var d2)) return false;
                    var angle = AngleBetween(b - a, d2 - c2, def.AngleViewAxis);
                    if (!angle.HasValue) return false;
                    value = angle.Value;
                    return true;
                }

            default:
                return false;
        }
    }

    /// <summary>How many entries of <see cref="MeasurementDefinition.VertexRefNames"/> a kind reads:
    /// 4 for <see cref="MeasurementKind.RatioDistance"/>, <see cref="MeasurementKind.Angle"/> and
    /// <see cref="MeasurementKind.TorsoTrace"/> (three sternum points, then the widest-chest point), 0 for
    /// <see cref="MeasurementKind.MeasurementRatio"/> (it reads other measurements), else 2
    /// (<see cref="MeasurementKind.RegionVolume"/> reads none, but its callers check that kind first).</summary>
    public static int VertexRefCount(MeasurementKind kind) => kind switch
    {
        MeasurementKind.RatioDistance or MeasurementKind.Angle or MeasurementKind.TorsoTrace => 4,
        MeasurementKind.MeasurementRatio => 0,
        MeasurementKind.MidlineProfile => 1, // the navel
        _ => 2,
    };

    /// <summary>True for the kinds that read a named region (<see cref="MeasurementDefinition.RegionRefName"/>):
    /// <see cref="MeasurementKind.RegionVolume"/> and <see cref="MeasurementKind.Girth"/> (instead of key vertices),
    /// and <see cref="MeasurementKind.TorsoTrace"/> / <see cref="MeasurementKind.MidlineProfile"/> (alongside their key
    /// vertices).</summary>
    public static bool ReadsRegion(MeasurementKind kind) =>
        kind == MeasurementKind.RegionVolume || kind == MeasurementKind.Girth || kind == MeasurementKind.TorsoTrace
        || kind == MeasurementKind.MidlineProfile;

    /// <summary>Names of the measurements that are written to the measurement cache (and fingerprinted, so they
    /// count toward cache completeness): exactly the <see cref="MeasurementDefinition.Enabled"/> rows. First row
    /// wins on duplicate names, matching the evaluator. A disabled row read by an enabled ratio is evaluated
    /// (<see cref="ActiveMeasurementNames"/>) but not cached: the ratio uses it as a map to its operand's
    /// definition, computes it on the fly, and only the ratio's value is kept.</summary>
    public static HashSet<string> CachedMeasurementNames(IEnumerable<MeasurementDefinition?>? definitions)
    {
        var cached = new HashSet<string>(StringComparer.Ordinal);
        if (definitions == null) return cached;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var d in definitions)
        {
            if (d == null || string.IsNullOrEmpty(d.Name) || !seen.Add(d.Name)) continue;
            if (d.Enabled) cached.Add(d.Name);
        }
        return cached;
    }

    /// <summary>Names of the measurements that are evaluated: every <see cref="MeasurementDefinition.Enabled"/>
    /// row, plus (transitively) every operand an enabled <see cref="MeasurementKind.MeasurementRatio"/> reads,
    /// even when that operand is itself disabled. Only the enabled ones are cached
    /// (<see cref="CachedMeasurementNames"/>); a disabled operand is computed for the ratio and then dropped.
    /// First row wins on duplicate names, matching the evaluator.</summary>
    public static HashSet<string> ActiveMeasurementNames(IEnumerable<MeasurementDefinition?>? definitions)
    {
        var active = new HashSet<string>(StringComparer.Ordinal);
        if (definitions == null) return active;
        var byName = new Dictionary<string, MeasurementDefinition>(StringComparer.Ordinal);
        foreach (var d in definitions)
            if (d != null && !string.IsNullOrEmpty(d.Name) && !byName.ContainsKey(d.Name)) byName[d.Name] = d;

        var queue = new Queue<string>();
        foreach (var d in byName.Values)
            if (d.Enabled && active.Add(d.Name)) queue.Enqueue(d.Name);
        while (queue.Count > 0)
        {
            if (!byName.TryGetValue(queue.Dequeue(), out var def) || def.Kind != MeasurementKind.MeasurementRatio) continue;
            if (!TryGetRatioOperands(def, out var num, out var den)) continue;
            if (byName.ContainsKey(num) && active.Add(num)) queue.Enqueue(num);
            if (byName.ContainsKey(den) && active.Add(den)) queue.Enqueue(den);
        }
        return active;
    }

    /// <summary>Evaluates every <see cref="MeasurementKind.MeasurementRatio"/> in <paramref name="definitions"/>
    /// from the already-computed <paramref name="values"/> (name → value), writing each result back into
    /// <paramref name="values"/>. Repeats until nothing new resolves, so a ratio that reads another ratio fills
    /// in once its operand has; cycles never resolve. First definition wins on duplicate names, matching the
    /// evaluator. <paramref name="include"/> (null = all) limits which ratios are evaluated. Returns the
    /// names of the ratios that could not be resolved.</summary>
    public static List<string> EvaluateMeasurementRatios(
        IEnumerable<MeasurementDefinition?>? definitions,
        IDictionary<string, float> values,
        Func<string, bool>? include = null)
    {
        var pending = new List<MeasurementDefinition>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (definitions != null)
        {
            foreach (var def in definitions)
            {
                if (def == null || string.IsNullOrEmpty(def.Name) || !seen.Add(def.Name)) continue;
                if (def.Kind != MeasurementKind.MeasurementRatio) continue;
                if (include != null && !include(def.Name)) continue;
                if (values.ContainsKey(def.Name)) continue;
                pending.Add(def);
            }
        }
        var considered = new List<MeasurementDefinition>(pending); // first-occurrence ratios only

        bool progressed = true;
        while (progressed && pending.Count > 0)
        {
            progressed = false;
            for (int i = pending.Count - 1; i >= 0; i--)
            {
                var def = pending[i];
                if (!TryGetRatioOperands(def, out var num, out var den)) continue;
                if (!values.TryGetValue(num, out var n) || !values.TryGetValue(den, out var d)) continue;
                pending.RemoveAt(i);
                progressed = true;
                if (TryDivideMeasurements(n, d, out var v)) values[def.Name] = v;
            }
        }

        // A ratio shadowed by an earlier row of the same name was never considered, so it isn't reported:
        // that earlier row's own result (or failure reason) stands.
        return considered.Where(d => !values.ContainsKey(d.Name)).Select(d => d.Name).ToList();
    }

    /// <summary>The [numerator, denominator] measurement names of a <see cref="MeasurementKind.MeasurementRatio"/>;
    /// false when the definition doesn't name two operands.</summary>
    public static bool TryGetRatioOperands(MeasurementDefinition? def, out string numerator, out string denominator)
    {
        numerator = denominator = "";
        if (def?.MeasurementRefNames == null || def.MeasurementRefNames.Count < 2) return false;
        numerator = def.MeasurementRefNames[0]?.Trim() ?? "";
        denominator = def.MeasurementRefNames[1]?.Trim() ?? "";
        return numerator.Length > 0 && denominator.Length > 0;
    }

    /// <summary>numerator / denominator, refusing a denominator within 1e-6 of zero (either sign). Shared by the
    /// evaluator and <see cref="MeasurementDerivation"/> so cached and live values agree.</summary>
    public static bool TryDivideMeasurements(float numerator, float denominator, out float value)
    {
        value = 0f;
        if (Math.Abs(denominator) < 1e-6f || float.IsNaN(numerator) || float.IsNaN(denominator)) return false;
        value = numerator / denominator;
        return true;
    }

    /// <summary>Angle in degrees (0..180) between directions <paramref name="u"/> and <paramref name="v"/>,
    /// after dropping the <paramref name="viewAxis"/> component of both (projection onto the plane
    /// perpendicular to it; null = full 3D). Null when either projected direction is degenerate.
    /// Computed with atan2(|u x v|, u . v), which stays accurate near 0 and 180 where acos does not.</summary>
    public static float? AngleBetween(OpenTK.Mathematics.Vector3 u, OpenTK.Mathematics.Vector3 v, MeasurementAxis? viewAxis)
    {
        switch (viewAxis)
        {
            case MeasurementAxis.X: u.X = 0f; v.X = 0f; break;
            case MeasurementAxis.Y: u.Y = 0f; v.Y = 0f; break;
            case MeasurementAxis.Z: u.Z = 0f; v.Z = 0f; break;
        }
        if (u.LengthSquared < 1e-12f || v.LengthSquared < 1e-12f) return null;
        double cross = OpenTK.Mathematics.Vector3.Cross(u, v).Length;
        double dot = OpenTK.Mathematics.Vector3.Dot(u, v);
        return (float)(Math.Atan2(cross, dot) * 180.0 / Math.PI);
    }

    /// <summary>Resolves one named key vertex to its current position exactly as
    /// <see cref="TryEvaluate(MeasurementDefinition, IReadOnlyDictionary{string, NamedKeyVertex}, VertexLookup, ShapePositionsLookup?, ShapeBoneInfoLookup?, IReadOnlyDictionary{string, RegionVolumeEvaluator.ResolvedRegion}?, ShapePositionsLookup?, out float)"/>
    /// does for a measurement's endpoints — BoundingBox / Region / Coordinate strategies re-resolve
    /// against the supplied geometry. Used to draw a measurement's lines on a mesh other than the
    /// live preview (Show Spread's offscreen thumbnails), where a cached vertex index would be wrong.</summary>
    public static bool TryResolveKeyVertex(string vertexRefName, IReadOnlyDictionary<string, NamedKeyVertex> keyVertsByName, VertexLookup lookup, ShapePositionsLookup? shapeLookup, ShapeBoneInfoLookup? boneLookup, IReadOnlyDictionary<string, RegionVolumeEvaluator.ResolvedRegion>? resolvedRegions, ShapePositionsLookup? zeroedShapeLookup, out OpenTK.Mathematics.Vector3 pos)
        => TryResolve(vertexRefName, keyVertsByName, lookup, shapeLookup, boneLookup, resolvedRegions, zeroedShapeLookup, null, out pos);

    /// <summary>As the overload above, with a triangle-index lookup so a Coordinate key vertex resolves to its
    /// zeroed-surface point (<see cref="ResolveCoordinateAnchor"/>) instead of the nearest vertex.</summary>
    public static bool TryResolveKeyVertex(string vertexRefName, IReadOnlyDictionary<string, NamedKeyVertex> keyVertsByName, VertexLookup lookup, ShapePositionsLookup? shapeLookup, ShapeBoneInfoLookup? boneLookup, IReadOnlyDictionary<string, RegionVolumeEvaluator.ResolvedRegion>? resolvedRegions, ShapePositionsLookup? zeroedShapeLookup, Func<string, int[]?>? indicesLookup, out OpenTK.Mathematics.Vector3 pos)
        => TryResolve(vertexRefName, keyVertsByName, lookup, shapeLookup, boneLookup, resolvedRegions, zeroedShapeLookup, indicesLookup, out pos);

    /// <summary>
    /// Where a <see cref="KeyVertexStrategy.Coordinate"/> key vertex sits on the zeroed mesh: a triangle
    /// (<see cref="A"/>, <see cref="B"/>, <see cref="C"/>) and barycentric weights, so its deformed position is
    /// the same blend of the three deformed vertices. A stored position that coincides with a vertex (every
    /// in-app pick does) is that vertex at weight 1 -- exactly the old nearest-vertex result. One that doesn't
    /// (a profile carried over from another body type's mesh) keeps its exact surface location instead of
    /// snapping up to half an edge away, which short-segment measurements cannot absorb.
    /// </summary>
    public readonly record struct CoordinateAnchor(int A, int B, int C, float Wa, float Wb, float Wc)
    {
        /// <summary>The vertex carrying the most weight: the index cached for marker display.</summary>
        public int Dominant => Wa >= Wb && Wa >= Wc ? A : (Wb >= Wc ? B : C);

        public static CoordinateAnchor AtVertex(int v) => new(v, v, v, 1f, 0f, 0f);
    }

    // Anchors depend only on the zeroed positions + triangles + stored coordinate. The headless Match Presets
    // scan reuses one zeroed snapshot and index buffer for every row (and evaluates rows in parallel), so the
    // projection is cached per array instance; arrays are treated as immutable, as every caller already does.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<OpenTK.Mathematics.Vector3[],
        System.Runtime.CompilerServices.ConditionalWeakTable<int[], Dictionary<OpenTK.Mathematics.Vector3, CoordinateAnchor>>> _anchorCache = new();

    /// <summary>
    /// Resolves a stored zeroed-space position against the current zeroed mesh. A vertex within
    /// <see cref="RegionVolumeEvaluator.DefaultVertexEditMatchEps"/> wins outright (with the usual index hint,
    /// so seam duplicates resolve as before); otherwise the closest point on the surface given by
    /// <paramref name="indices"/>. Without indices, the global nearest vertex (the pre-surface behavior).
    /// </summary>
    public static CoordinateAnchor ResolveCoordinateAnchor(OpenTK.Mathematics.Vector3[] zeroed, int[]? indices, OpenTK.Mathematics.Vector3 stored, int indexHint = -1)
    {
        int nearest = RegionVolumeEvaluator.MatchNearestVertex(zeroed, stored, indexHint);
        if (nearest < 0) return CoordinateAnchor.AtVertex(-1);
        float eps = RegionVolumeEvaluator.DefaultVertexEditMatchEps;
        if (indices == null || indices.Length < 3 || (zeroed[nearest] - stored).LengthSquared <= eps * eps)
            return CoordinateAnchor.AtVertex(nearest);

        var byIndices = _anchorCache.GetValue(zeroed, _ => new());
        var cache = byIndices.GetValue(indices, _ => new());
        lock (cache)
        {
            if (cache.TryGetValue(stored, out var hit)) return hit;
        }
        var anchor = ProjectOntoSurface(zeroed, indices, stored, (zeroed[nearest] - stored).Length) ?? CoordinateAnchor.AtVertex(nearest);
        lock (cache)
        {
            cache[stored] = anchor;
        }
        return anchor;
    }

    /// <summary>Closest point on the triangle mesh to <paramref name="p"/>. A triangle is tested exactly only if
    /// its bounding sphere can beat <paramref name="nearestVertexDist"/> (the closest surface point is never
    /// farther than the nearest vertex). Null when no valid triangle is found.</summary>
    private static CoordinateAnchor? ProjectOntoSurface(OpenTK.Mathematics.Vector3[] P, int[] T, OpenTK.Mathematics.Vector3 p, float nearestVertexDist)
    {
        double best = double.MaxValue;
        CoordinateAnchor? result = null;
        for (int t = 0; t + 2 < T.Length; t += 3)
        {
            int ia = T[t], ib = T[t + 1], ic = T[t + 2];
            if ((uint)ia >= (uint)P.Length || (uint)ib >= (uint)P.Length || (uint)ic >= (uint)P.Length) continue;
            var a = P[ia]; var b = P[ib]; var c = P[ic];
            var centroid = (a + b + c) / 3f;
            float radius = MathF.Sqrt(MathF.Max((a - centroid).LengthSquared, MathF.Max((b - centroid).LengthSquared, (c - centroid).LengthSquared)));
            if ((p - centroid).Length - radius > nearestVertexDist) continue;
            var (q, wa, wb, wc) = ClosestPointOnTriangle(p, a, b, c);
            double d = (p - q).LengthSquared;
            if (d < best)
            {
                best = d;
                result = new CoordinateAnchor(ia, ib, ic, wa, wb, wc);
            }
        }
        return result;
    }

    /// <summary>Closest point on triangle (a, b, c) to p, with its barycentric weights (Ericson, Real-Time
    /// Collision Detection 5.1.5). Degenerate triangles fall to the nearest vertex/edge region.</summary>
    public static (OpenTK.Mathematics.Vector3 Point, float Wa, float Wb, float Wc) ClosestPointOnTriangle(
        OpenTK.Mathematics.Vector3 p, OpenTK.Mathematics.Vector3 a, OpenTK.Mathematics.Vector3 b, OpenTK.Mathematics.Vector3 c)
    {
        var ab = b - a; var ac = c - a; var ap = p - a;
        float d1 = OpenTK.Mathematics.Vector3.Dot(ab, ap), d2 = OpenTK.Mathematics.Vector3.Dot(ac, ap);
        if (d1 <= 0f && d2 <= 0f) return (a, 1f, 0f, 0f);
        var bp = p - b;
        float d3 = OpenTK.Mathematics.Vector3.Dot(ab, bp), d4 = OpenTK.Mathematics.Vector3.Dot(ac, bp);
        if (d3 >= 0f && d4 <= d3) return (b, 0f, 1f, 0f);
        float vc = d1 * d4 - d3 * d2;
        if (vc <= 0f && d1 >= 0f && d3 <= 0f)
        {
            float v = d1 / (d1 - d3);
            return (a + v * ab, 1f - v, v, 0f);
        }
        var cp = p - c;
        float d5 = OpenTK.Mathematics.Vector3.Dot(ab, cp), d6 = OpenTK.Mathematics.Vector3.Dot(ac, cp);
        if (d6 >= 0f && d5 <= d6) return (c, 0f, 0f, 1f);
        float vb = d5 * d2 - d1 * d6;
        if (vb <= 0f && d2 >= 0f && d6 <= 0f)
        {
            float w = d2 / (d2 - d6);
            return (a + w * ac, 1f - w, 0f, w);
        }
        float va = d3 * d6 - d5 * d4;
        if (va <= 0f && (d4 - d3) >= 0f && (d5 - d6) >= 0f)
        {
            float w = (d4 - d3) / ((d4 - d3) + (d5 - d6));
            return (b + w * (c - b), 0f, 1f - w, w);
        }
        float denom = va + vb + vc;
        if (MathF.Abs(denom) < 1e-20f) return (a, 1f, 0f, 0f);
        float vv = vb / denom, ww = vc / denom;
        return (a + ab * vv + ac * ww, 1f - vv - ww, vv, ww);
    }

    private static bool TryResolve(string vertexRefName, IReadOnlyDictionary<string, NamedKeyVertex> keyVertsByName, VertexLookup lookup, ShapePositionsLookup? shapeLookup, ShapeBoneInfoLookup? boneLookup, IReadOnlyDictionary<string, RegionVolumeEvaluator.ResolvedRegion>? resolvedRegions, ShapePositionsLookup? zeroedShapeLookup, Func<string, int[]?>? indicesLookup, out OpenTK.Mathematics.Vector3 pos)
    {
        pos = default;
        if (string.IsNullOrEmpty(vertexRefName)) return false;
        if (!keyVertsByName.TryGetValue(vertexRefName, out var kv) || kv == null) return false;

        if (kv.Strategy == KeyVertexStrategy.BoundingBox || kv.Strategy == KeyVertexStrategy.Region)
        {
            if (shapeLookup == null) return false;

            // Region strategy: the candidate set is the named region's member vertices (resolved in
            // zeroed space), and positions/bone-info come from the region's shape. Bail out cleanly
            // when the region is missing or has no members so the row reads as unresolved.
            HashSet<int>? regionMembers = null;
            string shapeName = kv.ShapeName;
            if (kv.Strategy == KeyVertexStrategy.Region)
            {
                if (resolvedRegions == null
                    || string.IsNullOrEmpty(kv.RegionRefName)
                    || !resolvedRegions.TryGetValue(kv.RegionRefName, out var region)
                    || region == null
                    || region.MemberVertexIndices.Length == 0)
                {
                    return false;
                }
                regionMembers = new HashSet<int>(region.MemberVertexIndices);
                shapeName = region.ShapeName; // member indices live in the region's shape index space
            }

            var positions = shapeLookup(shapeName);
            if (positions == null || positions.Length == 0) return false;
            // Paired criteria need to see peer rows to find their sibling. Build the lookup
            // only when it matters so non-paired resolution stays cheap.
            Func<NamedKeyVertex, NamedKeyVertex?>? findSibling = null;
            if (IsPairCriterion(kv.Criterion))
            {
                findSibling = self => FindPairSibling(self, keyVertsByName.Values);
            }
            // Bone-info is only fetched when the criterion actually consults it; for everything
            // else the lookup stays a no-op so non-skinned shapes (and host code that doesn't
            // bother to surface a boneLookup) keep working unchanged.
            int[]? boneIndices = null;
            float[]? boneWeights = null;
            if (IsBoneTransitionCriterion(kv.Criterion) && boneLookup != null)
            {
                (boneIndices, boneWeights) = boneLookup(shapeName);
            }
            int? idx = FindBestInBox(positions, kv, kv.Criterion, findSibling, boneIndices, boneWeights, regionMembers);
            if (idx == null) return false;
            kv.VertexIndex = idx.Value; // cache for marker display / downstream lookups
            pos = positions[idx.Value];
            return true;
        }

        if (kv.Strategy == KeyVertexStrategy.Coordinate)
        {
            // Resolve the stored zeroed-space position against the current zeroed mesh (renumber-/variant-
            // stable, like a region vertex edit): a coinciding vertex, else -- with triangles available -- the
            // closest surface point, read on the DEFORMED mesh as the same barycentric blend. Without
            // triangles it is the nearest vertex; without a zeroed lookup (older overloads / unit tests) the
            // cached VertexIndex is kept and the row degrades to Explicit behavior.
            var zeroed = zeroedShapeLookup?.Invoke(kv.ShapeName);
            if (zeroed != null && zeroed.Length > 0)
            {
                var anchor = ResolveCoordinateAnchor(zeroed, indicesLookup?.Invoke(kv.ShapeName),
                    new OpenTK.Mathematics.Vector3(kv.CoordX, kv.CoordY, kv.CoordZ), kv.VertexIndex);
                if (anchor.A >= 0)
                {
                    kv.VertexIndex = anchor.Dominant; // cache for marker display / downstream lookups
                    if (anchor.Wa < 1f)
                    {
                        var pa = lookup(kv.ShapeName, anchor.A);
                        var pb = lookup(kv.ShapeName, anchor.B);
                        var pc = lookup(kv.ShapeName, anchor.C);
                        if (pa == null || pb == null || pc == null) return false;
                        pos = anchor.Wa * pa.Value + anchor.Wb * pb.Value + anchor.Wc * pc.Value;
                        return true;
                    }
                }
            }
        }

        var p = lookup(kv.ShapeName, kv.VertexIndex);
        if (p == null) return false;
        pos = p.Value;
        return true;
    }

    /// <summary>Scan a mesh's positions for the vertex inside the <see cref="NamedKeyVertex"/>'s AABB
    /// that best satisfies <paramref name="criterion"/>. Returns null if no vertex falls inside the box.
    /// Exposed for viewer-side marker refresh, which needs to re-resolve BB entries when the mesh deforms.
    /// <para><paramref name="findSibling"/> is consulted only for paired criteria (<c>*Pair*X</c>); given
    /// <paramref name="kv"/>, it must return the partner row (same ShapeName, identical box, opposite pair
    /// criterion) or null. When a sibling is missing the method falls back to the non-paired criterion so
    /// half-built profiles still resolve.</para></summary>
    public static int? FindBestInBox(OpenTK.Mathematics.Vector3[] positions, NamedKeyVertex kv, BoundingBoxCriterion criterion, Func<NamedKeyVertex, NamedKeyVertex?>? findSibling = null, int[]? boneIndices = null, float[]? boneWeights = null, HashSet<int>? regionMembers = null)
    {
        if (positions == null || positions.Length == 0) return null;

        // Candidate context: in BoundingBox mode the gate is "inside kv's AABB" and the frame is
        // that same AABB. In Region mode (regionMembers != null) the gate is "index ∈ member set"
        // and the frame is the AABB of the member vertices' (deformed) positions — used by the
        // band/tube/bone criteria for binning, tube tolerances and anchor centers. Every helper
        // reads only `cand`, so the two strategies share one code path and BoundingBox stays
        // byte-identical when regionMembers is null.
        CandidateRegion cand;
        if (regionMembers != null)
        {
            if (!TryComputeMemberAabb(positions, regionMembers, out var rmin, out var rmax)) return null;
            cand = CandidateRegion.FromMembers(regionMembers, rmin, rmax);
        }
        else
        {
            cand = CandidateRegion.FromBox(kv);
        }

        switch (criterion)
        {
            case BoundingBoxCriterion.PinchMinX: return FindPinchOrBulge(positions, in cand, measureAxis: 0, lowSide: true,  wantPinch: true);
            case BoundingBoxCriterion.PinchMaxX: return FindPinchOrBulge(positions, in cand, measureAxis: 0, lowSide: false, wantPinch: true);
            case BoundingBoxCriterion.BulgeMinX: return FindPinchOrBulge(positions, in cand, measureAxis: 0, lowSide: true,  wantPinch: false);
            case BoundingBoxCriterion.BulgeMaxX: return FindPinchOrBulge(positions, in cand, measureAxis: 0, lowSide: false, wantPinch: false);
            // Front-back (Z) analogs. Band slicing stays along Y; only the measured thickness axis
            // differs (Z = front-back). "Front" = smallest Z (Min), "back" = largest Z (Max).
            case BoundingBoxCriterion.PinchMinZ: return FindPinchOrBulge(positions, in cand, measureAxis: 2, lowSide: true,  wantPinch: true);
            case BoundingBoxCriterion.PinchMaxZ: return FindPinchOrBulge(positions, in cand, measureAxis: 2, lowSide: false, wantPinch: true);
            case BoundingBoxCriterion.BulgeMinZ: return FindPinchOrBulge(positions, in cand, measureAxis: 2, lowSide: true,  wantPinch: false);
            case BoundingBoxCriterion.BulgeMaxZ: return FindPinchOrBulge(positions, in cand, measureAxis: 2, lowSide: false, wantPinch: false);
            case BoundingBoxCriterion.BoneTransitionMinX:
            case BoundingBoxCriterion.BoneTransitionMaxX:
            {
                bool leftSide = criterion == BoundingBoxCriterion.BoneTransitionMinX;
                // Skinning data is required for the algorithm to mean anything. Without it
                // (unskinned shape, host that doesn't surface a boneLookup), degrade to plain
                // axis-extreme so the row still resolves — same fallback shape as the unpaired
                // degradation path for Pinch/Bulge pairs.
                if (boneIndices == null || boneWeights == null)
                {
                    return FindAxisExtremum(positions, in cand, axis: 0, wantMax: !leftSide);
                }
                return FindBoneTransitionX(positions, boneIndices, boneWeights, in cand, leftSide);
            }
            case BoundingBoxCriterion.BoneTransitionPairMinX:
            case BoundingBoxCriterion.BoneTransitionPairMaxX:
            {
                bool leftSide = criterion == BoundingBoxCriterion.BoneTransitionPairMinX;
                if (boneIndices == null || boneWeights == null)
                {
                    return FindAxisExtremum(positions, in cand, axis: 0, wantMax: !leftSide);
                }
                var sibling = findSibling?.Invoke(kv);
                if (sibling != null)
                {
                    return FindPairedBoneTransitionX(positions, boneIndices, boneWeights, in cand, leftSide);
                }
                // No sibling — degrade to the non-paired equivalent so the row still resolves.
                return FindBoneTransitionX(positions, boneIndices, boneWeights, in cand, leftSide);
            }
            case BoundingBoxCriterion.PinchPairMinX:
            case BoundingBoxCriterion.PinchPairMaxX:
            case BoundingBoxCriterion.BulgePairMinX:
            case BoundingBoxCriterion.BulgePairMaxX:
            case BoundingBoxCriterion.PinchPairMinZ:
            case BoundingBoxCriterion.PinchPairMaxZ:
            case BoundingBoxCriterion.BulgePairMinZ:
            case BoundingBoxCriterion.BulgePairMaxZ:
            {
                int measureAxis = PinchBulgeMeasureAxis(criterion);
                var sibling = findSibling?.Invoke(kv);
                if (sibling != null)
                {
                    return FindPairedPinchOrBulge(positions, in cand, measureAxis, lowSide: IsPairLowSide(criterion), wantPinch: IsPairPinch(criterion));
                }
                // No sibling — degrade to the non-paired equivalent so the row still resolves.
                return FindPinchOrBulge(positions, in cand, measureAxis, lowSide: IsPairLowSide(criterion), wantPinch: IsPairPinch(criterion));
            }
            case BoundingBoxCriterion.MinYLeftOfX:  return FindExtremumOnXSide(positions, in cand, leftSide: true,  wantMax: false, useY: true);
            case BoundingBoxCriterion.MinYRightOfX: return FindExtremumOnXSide(positions, in cand, leftSide: false, wantMax: false, useY: true);
            case BoundingBoxCriterion.MaxYLeftOfX:  return FindExtremumOnXSide(positions, in cand, leftSide: true,  wantMax: true,  useY: true);
            case BoundingBoxCriterion.MaxYRightOfX: return FindExtremumOnXSide(positions, in cand, leftSide: false, wantMax: true,  useY: true);
            case BoundingBoxCriterion.MinZLeftOfX:  return FindExtremumOnXSide(positions, in cand, leftSide: true,  wantMax: false, useY: false);
            case BoundingBoxCriterion.MinZRightOfX: return FindExtremumOnXSide(positions, in cand, leftSide: false, wantMax: false, useY: false);
            case BoundingBoxCriterion.MaxZLeftOfX:  return FindExtremumOnXSide(positions, in cand, leftSide: true,  wantMax: true,  useY: false);
            case BoundingBoxCriterion.MaxZRightOfX: return FindExtremumOnXSide(positions, in cand, leftSide: false, wantMax: true,  useY: false);
            case BoundingBoxCriterion.MaxXAtCenter: return FindClosestToBoxFaceCenter(positions, in cand, axis: 0, wantMax: true);
            case BoundingBoxCriterion.MinXAtCenter: return FindClosestToBoxFaceCenter(positions, in cand, axis: 0, wantMax: false);
            case BoundingBoxCriterion.MaxYAtCenter: return FindClosestToBoxFaceCenter(positions, in cand, axis: 1, wantMax: true);
            case BoundingBoxCriterion.MinYAtCenter: return FindClosestToBoxFaceCenter(positions, in cand, axis: 1, wantMax: false);
            case BoundingBoxCriterion.MaxZAtCenter: return FindClosestToBoxFaceCenter(positions, in cand, axis: 2, wantMax: true);
            case BoundingBoxCriterion.MinZAtCenter: return FindClosestToBoxFaceCenter(positions, in cand, axis: 2, wantMax: false);
        }

        bool wantMax = criterion == BoundingBoxCriterion.MaxX
                    || criterion == BoundingBoxCriterion.MaxY
                    || criterion == BoundingBoxCriterion.MaxZ;

        int bestIdx = -1;
        float bestVal = wantMax ? float.MinValue : float.MaxValue;

        for (int i = 0; i < positions.Length; i++)
        {
            var p = positions[i];
            if (!cand.Contains(i, p)) continue;

            float val = criterion switch
            {
                BoundingBoxCriterion.MaxX or BoundingBoxCriterion.MinX => p.X,
                BoundingBoxCriterion.MaxY or BoundingBoxCriterion.MinY => p.Y,
                _ => p.Z,
            };

            bool isBest = wantMax ? val > bestVal : val < bestVal;
            if (isBest) { bestVal = val; bestIdx = i; }
        }

        return bestIdx >= 0 ? bestIdx : null;
    }

    /// <summary>The candidate set + geometric frame that the criterion helpers operate over.
    /// <para><b>Gate</b> (<see cref="Contains"/>): which vertices are eligible. In box mode this is
    /// "inside the AABB"; in region mode it is "index is in the member set".</para>
    /// <para><b>Frame</b> (<see cref="Min"/>/<see cref="Max"/>): the reference AABB the band/tube/bone
    /// criteria slice and center against. In box mode it is the row's box; in region mode it is the AABB
    /// of the member vertices' deformed positions.</para>
    /// Passed <c>in</c> to keep the readonly struct copy-free on the hot per-vertex loops.</summary>
    private readonly struct CandidateRegion
    {
        public readonly OpenTK.Mathematics.Vector3 Min;
        public readonly OpenTK.Mathematics.Vector3 Max;
        private readonly HashSet<int>? _members; // null => box mode: the gate is AABB containment.

        private CandidateRegion(OpenTK.Mathematics.Vector3 min, OpenTK.Mathematics.Vector3 max, HashSet<int>? members)
        {
            Min = min; Max = max; _members = members;
        }

        public static CandidateRegion FromBox(NamedKeyVertex kv) => new(
            new OpenTK.Mathematics.Vector3(kv.BoxMinX, kv.BoxMinY, kv.BoxMinZ),
            new OpenTK.Mathematics.Vector3(kv.BoxMaxX, kv.BoxMaxY, kv.BoxMaxZ),
            null);

        public static CandidateRegion FromMembers(HashSet<int> members, OpenTK.Mathematics.Vector3 min, OpenTK.Mathematics.Vector3 max)
            => new(min, max, members);

        /// <summary>Gate: is vertex <paramref name="index"/> (at position <paramref name="p"/>) a candidate?
        /// Region mode tests membership by index; box mode tests AABB containment of the position.</summary>
        public bool Contains(int index, OpenTK.Mathematics.Vector3 p)
        {
            if (_members != null) return _members.Contains(index);
            return p.X >= Min.X && p.X <= Max.X
                && p.Y >= Min.Y && p.Y <= Max.Y
                && p.Z >= Min.Z && p.Z <= Max.Z;
        }
    }

    /// <summary>AABB of the member vertices' positions (those member indices that are in range of the
    /// current mesh). Returns false when no member resolves — the Region key vertex then fails to
    /// resolve, exactly as a BoundingBox row whose box catches no vertices.</summary>
    private static bool TryComputeMemberAabb(OpenTK.Mathematics.Vector3[] positions, HashSet<int> members, out OpenTK.Mathematics.Vector3 min, out OpenTK.Mathematics.Vector3 max)
    {
        min = new OpenTK.Mathematics.Vector3(float.MaxValue);
        max = new OpenTK.Mathematics.Vector3(float.MinValue);
        bool any = false;
        foreach (int i in members)
        {
            if (i < 0 || i >= positions.Length) continue;
            var p = positions[i];
            if (p.X < min.X) min.X = p.X; if (p.X > max.X) max.X = p.X;
            if (p.Y < min.Y) min.Y = p.Y; if (p.Y > max.Y) max.Y = p.Y;
            if (p.Z < min.Z) min.Z = p.Z; if (p.Z > max.Z) max.Z = p.Z;
            any = true;
        }
        return any;
    }

    /// <summary>Slice the AABB's Y range into <c>BinCount</c> equal bands; per band, record the
    /// silhouette vertex on the chosen side of the measured axis (smallest value for the "low" side,
    /// largest for the "high" side) — that vertex is by definition the outer surface at that Y-level.
    /// Across bands, return the one whose recorded value is closest to the midline
    /// (<paramref name="wantPinch"/>=true) or farthest from it (<paramref name="wantPinch"/>=false).
    /// <para><paramref name="measureAxis"/> selects the thickness axis: 0 = X (left-right, waist-pinch /
    /// hip-bulge) or 2 = Z (front-back depth, e.g. bicep bulge). Band slicing is always along Y.
    /// <paramref name="lowSide"/>=true picks the smaller-value side (left for X, front for Z); false
    /// picks the larger-value side (right for X, back for Z). 20 bins balances resolution vs. noise
    /// for typical box sizes.</para></summary>
    private static int? FindPinchOrBulge(OpenTK.Mathematics.Vector3[] positions, in CandidateRegion cand, int measureAxis, bool lowSide, bool wantPinch)
    {
        const int BinCount = 20;

        float minY = cand.Min.Y, maxY = cand.Max.Y;

        float yRange = maxY - minY;
        if (yRange <= 1e-6f) return null;

        var bestIdxPerBin = new int[BinCount];
        var bestValPerBin = new float[BinCount];
        for (int i = 0; i < BinCount; i++)
        {
            bestIdxPerBin[i] = -1;
            bestValPerBin[i] = lowSide ? float.MaxValue : float.MinValue;
        }

        for (int i = 0; i < positions.Length; i++)
        {
            var p = positions[i];
            if (!cand.Contains(i, p)) continue;

            int bin = (int)((p.Y - minY) / yRange * BinCount);
            if (bin < 0) bin = 0;
            else if (bin >= BinCount) bin = BinCount - 1;

            float a = Component(in p, measureAxis);
            if (lowSide)
            {
                if (a < bestValPerBin[bin]) { bestValPerBin[bin] = a; bestIdxPerBin[bin] = i; }
            }
            else
            {
                if (a > bestValPerBin[bin]) { bestValPerBin[bin] = a; bestIdxPerBin[bin] = i; }
            }
        }

        int winnerBin = -1;
        // Initial bound is set so any real per-bin extremum "wins" on the first comparison.
        float chosenVal = wantPinch
            ? (lowSide ? float.MinValue : float.MaxValue)  // pinch-low wants LARGEST min; pinch-high wants SMALLEST max
            : (lowSide ? float.MaxValue : float.MinValue); // bulge-low wants SMALLEST min; bulge-high wants LARGEST max

        for (int b = 0; b < BinCount; b++)
        {
            if (bestIdxPerBin[b] < 0) continue;
            float v = bestValPerBin[b];
            bool isBest = wantPinch
                ? (lowSide ? v > chosenVal : v < chosenVal)
                : (lowSide ? v < chosenVal : v > chosenVal);
            if (isBest) { chosenVal = v; winnerBin = b; }
        }

        if (winnerBin < 0) return null;

        // Parabolic sub-bin refinement. Bin-discretization can place the true silhouette
        // extremum between two bins — the stored best vertex for the winning bin then sits
        // a fraction of a bin off the real pinch/bulge. Fitting a quadratic through the
        // winner and its two immediate neighbors (equally spaced) yields a closed-form
        // offset in bin units, which we use to shift the Y search band. We then rescan
        // positions within ±half-a-bin of the refined Y and return the silhouette vertex
        // in that narrow band, which can legitimately differ from the raw winner when
        // the band straddles a bin boundary.
        float binHeight = yRange / BinCount;
        float centerY = minY + (winnerBin + 0.5f) * binHeight;
        float refinedY = centerY;

        // Only attempt refinement when both immediate neighbors are occupied. Empty
        // neighbors (edge bins, sparse coverage) fall back to the unrefined winner center.
        if (winnerBin > 0 && winnerBin < BinCount - 1
            && bestIdxPerBin[winnerBin - 1] >= 0 && bestIdxPerBin[winnerBin + 1] >= 0)
        {
            float y0 = bestValPerBin[winnerBin - 1];
            float y1 = bestValPerBin[winnerBin];
            float y2 = bestValPerBin[winnerBin + 1];
            float denom = y0 - 2f * y1 + y2;
            if (MathF.Abs(denom) > 1e-6f)
            {
                // Standard discrete-parabola vertex offset, in bin widths.
                float offsetBins = 0.5f * (y0 - y2) / denom;
                // Clamp to ±half a bin so a near-flat fit can't extrapolate out of the
                // 3-bin window the fit was made over.
                if (offsetBins > 0.5f) offsetBins = 0.5f;
                else if (offsetBins < -0.5f) offsetBins = -0.5f;
                refinedY = centerY + offsetBins * binHeight;
            }
        }

        // Rescan for the silhouette vertex within a 1-bin-wide Y band centered on the
        // refined Y. The band spans two adjacent bins when refinedY is shifted, so the
        // chosen vertex can come from either the winner bin or its neighbor — which is
        // exactly the point of the refinement. Falls back to the winner bin's stored
        // best if the band happens to be empty (shouldn't occur given construction).
        float bandHalf = binHeight * 0.5f;
        float bandMinY = refinedY - bandHalf;
        float bandMaxY = refinedY + bandHalf;

        int chosenIdx = bestIdxPerBin[winnerBin];
        float chosenVal2 = lowSide ? float.MaxValue : float.MinValue;
        for (int i = 0; i < positions.Length; i++)
        {
            var p = positions[i];
            if (!cand.Contains(i, p)) continue;
            if (p.Y < bandMinY || p.Y > bandMaxY) continue;

            float a = Component(in p, measureAxis);
            if (lowSide)
            {
                if (a < chosenVal2) { chosenVal2 = a; chosenIdx = i; }
            }
            else
            {
                if (a > chosenVal2) { chosenVal2 = a; chosenIdx = i; }
            }
        }

        return chosenIdx;
    }

    /// <summary>Single-component accessor used by the pinch/bulge helpers so one code path serves
    /// both the X (left-right) and Z (front-back) measure axes. 0 = X, 1 = Y, 2 = Z.</summary>
    private static float Component(in OpenTK.Mathematics.Vector3 p, int axis) => axis == 0 ? p.X : (axis == 1 ? p.Y : p.Z);

    /// <summary>Debug-overlay snapshot of one Y-bin used by <see cref="FindPairedPinchOrBulge"/>.
    /// Exposes both side-vertex indices and the resulting paired thickness so a viewer overlay can
    /// draw one line per slice and highlight the winner. <c>HasMin</c>/<c>HasMax</c> distinguish
    /// "no vertex found on this side" (sparse bin) from a valid pick. <c>MinX</c>/<c>MaxX</c> and
    /// <c>Width</c> are along the snapshot's measure axis (X for the *X family, Z for the *Z family);
    /// the field names are historical.</summary>
    public struct BulgeBinSnapshot
    {
        public int BinIndex;
        public float BinYCenter;
        public int MinVertexIndex;
        public int MaxVertexIndex;
        public float MinX;   // min along the measure axis (X or Z); see GetPairXBinSnapshot.
        public float MaxX;   // max along the measure axis (X or Z).
        public bool HasMin;
        public bool HasMax;
        public bool IsWinner;
        public float Width;   // maxAxis - minAxis; only meaningful when HasMin && HasMax
    }

    /// <summary>Public read-only inspection of the per-Y-bin pairing used internally by
    /// <see cref="FindPairedPinchOrBulge"/>. Identical binning (20 bands) and identical box
    /// filtering, so the returned <see cref="BulgeBinSnapshot.IsWinner"/> matches what
    /// <see cref="FindBestInBox"/> would select for the corresponding paired criterion.
    /// <paramref name="measureAxis"/> selects the thickness axis (0 = X for the *X waist/hip family,
    /// 2 = Z for the *Z front-back family); band slicing is always along Y. Exposed for editor
    /// overlays — the marker resolution path continues to use the private routine. Returns null when
    /// the box is degenerate or no vertices fall inside it.</summary>
    public static BulgeBinSnapshot[]? GetPairXBinSnapshot(OpenTK.Mathematics.Vector3[] positions, NamedKeyVertex kv, bool wantPinch, int measureAxis = 0)
    {
        if (positions == null || positions.Length == 0) return null;
        const int BinCount = 20;
        float minX = kv.BoxMinX, maxX = kv.BoxMaxX;
        float minY = kv.BoxMinY, maxY = kv.BoxMaxY;
        float minZ = kv.BoxMinZ, maxZ = kv.BoxMaxZ;
        float yRange = maxY - minY;
        if (yRange <= 1e-6f) return null;

        var minIdxPerBin = new int[BinCount];
        var maxIdxPerBin = new int[BinCount];
        var minValPerBin = new float[BinCount];
        var maxValPerBin = new float[BinCount];
        for (int i = 0; i < BinCount; i++)
        {
            minIdxPerBin[i] = -1;
            maxIdxPerBin[i] = -1;
            minValPerBin[i] = float.MaxValue;
            maxValPerBin[i] = float.MinValue;
        }

        for (int i = 0; i < positions.Length; i++)
        {
            var p = positions[i];
            if (p.X < minX || p.X > maxX) continue;
            if (p.Y < minY || p.Y > maxY) continue;
            if (p.Z < minZ || p.Z > maxZ) continue;
            int bin = (int)((p.Y - minY) / yRange * BinCount);
            if (bin < 0) bin = 0;
            else if (bin >= BinCount) bin = BinCount - 1;
            float a = Component(in p, measureAxis);
            if (a < minValPerBin[bin]) { minValPerBin[bin] = a; minIdxPerBin[bin] = i; }
            if (a > maxValPerBin[bin]) { maxValPerBin[bin] = a; maxIdxPerBin[bin] = i; }
        }

        int winnerBin = -1;
        float chosenWidth = wantPinch ? float.MaxValue : float.MinValue;
        for (int b = 0; b < BinCount; b++)
        {
            if (minIdxPerBin[b] < 0 || maxIdxPerBin[b] < 0) continue;
            float width = maxValPerBin[b] - minValPerBin[b];
            bool isBest = wantPinch ? width < chosenWidth : width > chosenWidth;
            if (isBest) { chosenWidth = width; winnerBin = b; }
        }

        float binHeight = yRange / BinCount;
        var result = new BulgeBinSnapshot[BinCount];
        for (int b = 0; b < BinCount; b++)
        {
            bool hasMin = minIdxPerBin[b] >= 0;
            bool hasMax = maxIdxPerBin[b] >= 0;
            result[b] = new BulgeBinSnapshot
            {
                BinIndex = b,
                BinYCenter = minY + (b + 0.5f) * binHeight,
                MinVertexIndex = hasMin ? minIdxPerBin[b] : -1,
                MaxVertexIndex = hasMax ? maxIdxPerBin[b] : -1,
                MinX = hasMin ? minValPerBin[b] : 0f,
                MaxX = hasMax ? maxValPerBin[b] : 0f,
                HasMin = hasMin,
                HasMax = hasMax,
                IsWinner = b == winnerBin,
                Width = (hasMin && hasMax) ? (maxValPerBin[b] - minValPerBin[b]) : 0f,
            };
        }
        return result;
    }

    /// <summary>Joint-scan variant of <see cref="FindPinchOrBulge"/> used by the paired criteria.
    /// Collects both the low-side and high-side silhouette vertex per Y-bin (along
    /// <paramref name="measureAxis"/>), then picks the single bin that minimizes (pinch) or maximizes
    /// (bulge) the per-bin thickness. Returns the low- or high-side index of that winning bin depending
    /// on <paramref name="lowSide"/>. Because both rows of the pair call into this method, they
    /// naturally return indices from the same bin — callers get an aligned pair without having to
    /// communicate.</summary>

    private static int? FindPairedPinchOrBulge(OpenTK.Mathematics.Vector3[] positions, in CandidateRegion cand, int measureAxis, bool lowSide, bool wantPinch)
    {
        const int BinCount = 20;

        float minY = cand.Min.Y, maxY = cand.Max.Y;

        float yRange = maxY - minY;
        if (yRange <= 1e-6f) return null;

        var minIdxPerBin = new int[BinCount];
        var maxIdxPerBin = new int[BinCount];
        var minValPerBin = new float[BinCount];
        var maxValPerBin = new float[BinCount];
        for (int i = 0; i < BinCount; i++)
        {
            minIdxPerBin[i] = -1;
            maxIdxPerBin[i] = -1;
            minValPerBin[i] = float.MaxValue;
            maxValPerBin[i] = float.MinValue;
        }

        for (int i = 0; i < positions.Length; i++)
        {
            var p = positions[i];
            if (!cand.Contains(i, p)) continue;

            int bin = (int)((p.Y - minY) / yRange * BinCount);
            if (bin < 0) bin = 0;
            else if (bin >= BinCount) bin = BinCount - 1;

            float a = Component(in p, measureAxis);
            if (a < minValPerBin[bin]) { minValPerBin[bin] = a; minIdxPerBin[bin] = i; }
            if (a > maxValPerBin[bin]) { maxValPerBin[bin] = a; maxIdxPerBin[bin] = i; }
        }

        // Per-bin thickness. Only bins with both sides occupied are candidates — a half-populated
        // bin has no meaningful thickness.
        int winnerBin = -1;
        float chosenWidth = wantPinch ? float.MaxValue : float.MinValue;
        for (int b = 0; b < BinCount; b++)
        {
            if (minIdxPerBin[b] < 0 || maxIdxPerBin[b] < 0) continue;
            float width = maxValPerBin[b] - minValPerBin[b];
            bool isBest = wantPinch ? width < chosenWidth : width > chosenWidth;
            if (isBest) { chosenWidth = width; winnerBin = b; }
        }

        if (winnerBin < 0) return null;

        // Return the winning bin's stored optima directly. An earlier version of this
        // function did a parabolic-refinement-on-widths pass followed by a band rescan
        // within ±0.5 bin of the refined Y, but the rescan ran an independent smallest-X
        // search over that Y window — which can land on a different vertex than
        // minIdxPerBin[winnerBin] when the inner edge has many near-co-X silhouette
        // vertices spread across Z (i.e. virtually every body mesh in the dataset). The
        // resolver's pick then visibly drifts in Z away from the bin's actual stored
        // min/max — confirmed by the BulgeBin debug overlay. Skipping the rescan keeps
        // the resolver aligned with what the overlay (and the snapshot helper used by
        // it) shows. The sub-bin precision loss is bounded by binHeight (yRange / 20),
        // typically 0.5-0.7 model units on a thigh box, which is below the noise floor
        // of subsequent measurement ratios.
        return lowSide ? minIdxPerBin[winnerBin] : maxIdxPerBin[winnerBin];
    }

    /// <summary>True for the ten paired criteria that require joint sibling resolution: the
    /// left-right (<c>*Pair*X</c>) and front-back (<c>*Pair*Z</c>) Pinch/Bulge families plus the
    /// two BoneTransition pairs.</summary>
    public static bool IsPairCriterion(BoundingBoxCriterion criterion)
        => criterion == BoundingBoxCriterion.PinchPairMinX
        || criterion == BoundingBoxCriterion.PinchPairMaxX
        || criterion == BoundingBoxCriterion.BulgePairMinX
        || criterion == BoundingBoxCriterion.BulgePairMaxX
        || criterion == BoundingBoxCriterion.PinchPairMinZ
        || criterion == BoundingBoxCriterion.PinchPairMaxZ
        || criterion == BoundingBoxCriterion.BulgePairMinZ
        || criterion == BoundingBoxCriterion.BulgePairMaxZ
        || criterion == BoundingBoxCriterion.BoneTransitionPairMinX
        || criterion == BoundingBoxCriterion.BoneTransitionPairMaxX;

    /// <summary>True for the four criteria that need per-vertex skin weights to evaluate
    /// (two single-side + two paired). Gating <c>boneLookup</c> on this in <see cref="TryResolve"/>
    /// keeps the unrelated resolution paths from paying for a weight fetch they won't use.</summary>
    public static bool IsBoneTransitionCriterion(BoundingBoxCriterion criterion)
        => criterion == BoundingBoxCriterion.BoneTransitionMinX
        || criterion == BoundingBoxCriterion.BoneTransitionMaxX
        || criterion == BoundingBoxCriterion.BoneTransitionPairMinX
        || criterion == BoundingBoxCriterion.BoneTransitionPairMaxX;

    /// <summary>Returns the opposite-side partner of a paired criterion (Min ↔ Max within the same
    /// Pinch/Bulge/BoneTransition family). Throws for non-paired inputs since callers must gate on
    /// <see cref="IsPairCriterion"/>.</summary>
    public static BoundingBoxCriterion PartnerCriterion(BoundingBoxCriterion criterion) => criterion switch
    {
        BoundingBoxCriterion.PinchPairMinX => BoundingBoxCriterion.PinchPairMaxX,
        BoundingBoxCriterion.PinchPairMaxX => BoundingBoxCriterion.PinchPairMinX,
        BoundingBoxCriterion.BulgePairMinX => BoundingBoxCriterion.BulgePairMaxX,
        BoundingBoxCriterion.BulgePairMaxX => BoundingBoxCriterion.BulgePairMinX,
        BoundingBoxCriterion.PinchPairMinZ => BoundingBoxCriterion.PinchPairMaxZ,
        BoundingBoxCriterion.PinchPairMaxZ => BoundingBoxCriterion.PinchPairMinZ,
        BoundingBoxCriterion.BulgePairMinZ => BoundingBoxCriterion.BulgePairMaxZ,
        BoundingBoxCriterion.BulgePairMaxZ => BoundingBoxCriterion.BulgePairMinZ,
        BoundingBoxCriterion.BoneTransitionPairMinX => BoundingBoxCriterion.BoneTransitionPairMaxX,
        BoundingBoxCriterion.BoneTransitionPairMaxX => BoundingBoxCriterion.BoneTransitionPairMinX,
        _ => throw new ArgumentException($"Not a pair criterion: {criterion}", nameof(criterion)),
    };

    /// <summary>True for the "low" (smaller-coordinate) side of a paired Pinch/Bulge/BoneTransition
    /// criterion: left for the *X families (Min X), front for the *Z families (Min Z).</summary>
    private static bool IsPairLowSide(BoundingBoxCriterion criterion)
        => criterion == BoundingBoxCriterion.PinchPairMinX
        || criterion == BoundingBoxCriterion.BulgePairMinX
        || criterion == BoundingBoxCriterion.PinchPairMinZ
        || criterion == BoundingBoxCriterion.BulgePairMinZ
        || criterion == BoundingBoxCriterion.BoneTransitionPairMinX;

    /// <summary>True when a paired Pinch/Bulge criterion is a <em>pinch</em> (narrowest band) rather
    /// than a bulge (widest band). Covers both the *X and *Z families. Public for the editor's
    /// debug overlay, which needs the pinch/bulge flag to drive <see cref="GetPairXBinSnapshot"/>.</summary>
    public static bool IsPairPinch(BoundingBoxCriterion criterion)
        => criterion == BoundingBoxCriterion.PinchPairMinX
        || criterion == BoundingBoxCriterion.PinchPairMaxX
        || criterion == BoundingBoxCriterion.PinchPairMinZ
        || criterion == BoundingBoxCriterion.PinchPairMaxZ;

    /// <summary>The body axis a Pinch/Bulge criterion measures thickness along: Z (2) for the
    /// front-back (<c>*Z</c>) single-side and paired families, X (0) for the left-right (<c>*X</c>)
    /// families and everything else. Band slicing is always along Y regardless. Public so the
    /// editor's paired-bin overlay can pick the same axis the resolver uses.</summary>
    public static int PinchBulgeMeasureAxis(BoundingBoxCriterion criterion) => criterion switch
    {
        BoundingBoxCriterion.PinchMinZ or BoundingBoxCriterion.PinchMaxZ
        or BoundingBoxCriterion.BulgeMinZ or BoundingBoxCriterion.BulgeMaxZ
        or BoundingBoxCriterion.PinchPairMinZ or BoundingBoxCriterion.PinchPairMaxZ
        or BoundingBoxCriterion.BulgePairMinZ or BoundingBoxCriterion.BulgePairMaxZ => 2,
        _ => 0,
    };

    /// <summary>Scan vertices inside the AABB filtered to one side of the X=0 midline and return the
    /// index whose Y (when <paramref name="useY"/>) or Z (otherwise) is most extreme.
    /// <paramref name="leftSide"/> selects X&lt;0 (true) vs. X&gt;=0 (false);
    /// <paramref name="wantMax"/> selects the largest value (true) vs. smallest (false). Returns null
    /// when no vertex on the requested side falls inside the box. Used by the <c>MinY/MaxY/MinZ/MaxZ*OfX</c>
    /// criteria to author paired top/bottom or front/back landmarks where each side of the body
    /// contributes one anchor (e.g. lowest point of each foot, front-most point of each breast).</summary>
    private static int? FindExtremumOnXSide(OpenTK.Mathematics.Vector3[] positions, in CandidateRegion cand, bool leftSide, bool wantMax, bool useY)
    {
        int bestIdx = -1;
        float bestVal = wantMax ? float.MinValue : float.MaxValue;

        for (int i = 0; i < positions.Length; i++)
        {
            var p = positions[i];
            if (!cand.Contains(i, p)) continue;
            // Midline filter: left = strictly negative X, right = zero-or-positive X. The asymmetry
            // around 0 is intentional — a vertex exactly on the midline contributes to the right
            // side only, so the two paired rows partition the box without overlap.
            if (leftSide ? !(p.X < 0f) : !(p.X >= 0f)) continue;

            float v = useY ? p.Y : p.Z;
            bool isBest = wantMax ? v > bestVal : v < bestVal;
            if (isBest) { bestVal = v; bestIdx = i; }
        }

        return bestIdx >= 0 ? bestIdx : null;
    }

    /// <summary>Picks the primary-axis extremum vertex from inside a "central tube" along
    /// that axis — vertices that lie within a tolerance of the box midpoints on the two
    /// perpendicular axes. Implements the user's mental model of <c>Min/Max{X,Y,Z}AtCenter</c>:
    /// "the back-most (or top-most, etc.) vertex on the centerline".
    /// <para>The tolerance is set by a progressively-widened schedule of perpendicular
    /// fractions: 15% of each perpendicular half-extent first, then 30%, 50%, and finally
    /// 100% (the entire box). The loop accepts the tightest tube whose candidate count is
    /// ≥ 2, because the criterion is meaningful only when there are multiple near-center
    /// vertices to extremize over — a tube with one candidate returns the same vertex for
    /// MinZAtCenter and MaxZAtCenter, leaving paired PointDistance measurements at zero.
    /// The 100% step caps the loop for boxes that only intersect one side of the mesh; the
    /// algorithm then returns whatever single-vertex result that full-box pass produced
    /// (or null if the box is empty), so a poorly-drawn box degrades to a stable best-effort
    /// pick instead of an infinite loop or a silent null.</para>
    /// <para>This formulation replaces an earlier single-objective "Euclidean distance to
    /// face-center" pick that, on Z-elongated boxes, let a slightly-off-face but on-center
    /// vertex lose to a slightly-off-center vertex that was deeper on Z — the primary
    /// axis's magnitude dominated the distance. The tube formulation makes centering a
    /// hard constraint instead of a soft weight, which matches "AtCenter" semantically.</para></summary>
    private static int? FindClosestToBoxFaceCenter(OpenTK.Mathematics.Vector3[] positions, in CandidateRegion cand, int axis, bool wantMax)
    {
        float cx = (cand.Min.X + cand.Max.X) * 0.5f;
        float cy = (cand.Min.Y + cand.Max.Y) * 0.5f;
        float cz = (cand.Min.Z + cand.Max.Z) * 0.5f;

        // Schedule of perpendicular-tube fractions, applied to each perpendicular
        // half-extent. 0.15 is the "AtCenter" intent at full strength — tight enough that
        // a well-tessellated mesh resolves the criterion to a vertex clearly on the
        // centerline. 0.30 and 0.50 cover sparse-mesh cases (special-meso w=50 bicep was
        // the canonical example: one vertex landed in the 15% tube, so MinZAtCenter and
        // MaxZAtCenter both returned it and arm_thickness collapsed to zero). 1.00 is the
        // full half-extent — the tube becomes the entire box — and acts as the loop's
        // upper bound for one-sided-intersection boxes that can never reach 2 candidates.
        var fractions = new[] { 0.15f, 0.30f, 0.50f, 1.0f };

        int bestIdx = -1;

        foreach (var fraction in fractions)
        {
            float xTol = (cand.Max.X - cand.Min.X) * 0.5f * fraction;
            float yTol = (cand.Max.Y - cand.Min.Y) * 0.5f * fraction;
            float zTol = (cand.Max.Z - cand.Min.Z) * 0.5f * fraction;

            int passBestIdx = -1;
            float passBestPrimary = wantMax ? float.MinValue : float.MaxValue;
            int candidateCount = 0;

            for (int i = 0; i < positions.Length; i++)
            {
                var p = positions[i];
                if (!cand.Contains(i, p)) continue;

                switch (axis)
                {
                    case 0: // X primary → Y/Z perpendicular
                        if (MathF.Abs(p.Y - cy) > yTol) continue;
                        if (MathF.Abs(p.Z - cz) > zTol) continue;
                        break;
                    case 1: // Y primary → X/Z perpendicular
                        if (MathF.Abs(p.X - cx) > xTol) continue;
                        if (MathF.Abs(p.Z - cz) > zTol) continue;
                        break;
                    default: // Z primary → X/Y perpendicular
                        if (MathF.Abs(p.X - cx) > xTol) continue;
                        if (MathF.Abs(p.Y - cy) > yTol) continue;
                        break;
                }

                candidateCount++;
                float primary = axis == 0 ? p.X : (axis == 1 ? p.Y : p.Z);
                bool isBest = wantMax ? primary > passBestPrimary : primary < passBestPrimary;
                if (isBest) { passBestPrimary = primary; passBestIdx = i; }
            }

            // Overwrite the outer bestIdx with this iteration's pick. Tube candidates are
            // monotone non-decreasing in `fraction`, so a wider tube either retains or
            // adds to the previous pass's candidate set, and the new extremum is at least
            // as informative as the old one. The final iteration (fraction=1.0) thus
            // always produces a valid pick when any vertex sits in the box at all.
            bestIdx = passBestIdx;

            if (candidateCount >= 2) break;
        }

        return bestIdx >= 0 ? bestIdx : null;
    }

    /// <summary>Single-axis extremum inside the AABB. Lifted out of the default-case loop in
    /// <see cref="FindBestInBox"/> so the bone-transition fallback can call it directly without
    /// re-entering the public dispatch.</summary>
    private static int? FindAxisExtremum(OpenTK.Mathematics.Vector3[] positions, in CandidateRegion cand, int axis, bool wantMax)
    {
        int bestIdx = -1;
        float bestVal = wantMax ? float.MinValue : float.MaxValue;

        for (int i = 0; i < positions.Length; i++)
        {
            var p = positions[i];
            if (!cand.Contains(i, p)) continue;

            float val = axis == 0 ? p.X : (axis == 1 ? p.Y : p.Z);
            bool isBest = wantMax ? val > bestVal : val < bestVal;
            if (isBest) { bestVal = val; bestIdx = i; }
        }
        return bestIdx >= 0 ? bestIdx : null;
    }

    /// <summary>Bone-transition search. Anchors on the vertex closest to the AABB center, reads
    /// its dominant bone, then walks vertices on the chosen side of the box's X-center outward
    /// in X order. Returns the last vertex whose dominant bone matches the anchor's — the one
    /// immediately inboard of the first bone change. Use cases are anatomical seams: underarm
    /// (torso↔arm), wrist (forearm↔hand), neck base (spine↔head), etc. Configuration is
    /// implicit in box placement (the box center defines the root bone); no name lists needed.
    /// <para>"Dominant bone" is the bone with the highest weight among the (up to) 4 entries
    /// for that vertex — i.e. majority-flip detection. A vertex with weights {Spine2: 0.55,
    /// UpperArm: 0.45} is still classified Spine2; the transition triggers only after the
    /// UpperArm weight wins outright. Simpler than an epsilon-based "any non-root weight"
    /// rule and matches the user's wording. May be softened later if calibration shows it
    /// picks too far inboard.</para>
    /// <para>Trusts the user's box: no Y-slabbing inside the algorithm. If the box covers
    /// multiple Y heights with different bone transitions (e.g. armpit + shoulder), the
    /// outward X-walk may pick whichever transition has the smaller |X| — the user controls
    /// this by drawing a vertically tight box around the anatomical region they're after.</para></summary>
    private static int? FindBoneTransitionX(OpenTK.Mathematics.Vector3[] positions, int[] boneIndices, float[] boneWeights, in CandidateRegion cand, bool leftSide)
    {
        float cx = (cand.Min.X + cand.Max.X) * 0.5f;
        float cy = (cand.Min.Y + cand.Max.Y) * 0.5f;
        float cz = (cand.Min.Z + cand.Max.Z) * 0.5f;

        // Sanity-check the weight buffer matches the position count — a host that
        // accidentally hands in mismatched arrays would otherwise index out of bounds.
        if (boneIndices.Length < positions.Length * 4 || boneWeights.Length < positions.Length * 4)
        {
            return FindAxisExtremum(positions, in cand, axis: 0, wantMax: !leftSide);
        }

        // Single pass to find both (a) the anchor vertex (closest to box center, any side)
        // and (b) the per-side candidate list (vertices on the requested side of cx, sorted by
        // distance-from-center along X). Collecting indices into a List + sorting at the end
        // is O(N log K) where K = box vertex count — typically a few hundred at most, so the
        // overhead is negligible relative to the per-vertex inside-box test.
        int anchorIdx = -1;
        float anchorDistSq = float.MaxValue;
        var sideCandidates = new List<int>();

        for (int i = 0; i < positions.Length; i++)
        {
            var p = positions[i];
            if (!cand.Contains(i, p)) continue;

            float dx = p.X - cx, dy = p.Y - cy, dz = p.Z - cz;
            float distSq = dx * dx + dy * dy + dz * dz;
            if (distSq < anchorDistSq)
            {
                anchorDistSq = distSq;
                anchorIdx = i;
            }

            // Strict inequality so the anchor isn't included as a "side" candidate
            // when it happens to sit exactly on cx (rare but happens for symmetric boxes).
            if (leftSide ? p.X < cx : p.X > cx) sideCandidates.Add(i);
        }

        if (anchorIdx < 0) return null;
        int rootBone = GetDominantBone(anchorIdx, boneIndices, boneWeights);
        if (rootBone < 0)
        {
            // Anchor has no weight at all — degenerate skinning data. Fall back to axis
            // extremum rather than returning null, so the row at least picks SOMETHING.
            return FindAxisExtremum(positions, in cand, axis: 0, wantMax: !leftSide);
        }

        // Sort by distance from the center going outward: for the left side that's
        // descending X (start at largest X < cx, walk toward minX); for the right side
        // that's ascending X (start at smallest X > cx, walk toward maxX).
        if (leftSide)
            sideCandidates.Sort((a, b) => positions[b].X.CompareTo(positions[a].X));
        else
            sideCandidates.Sort((a, b) => positions[a].X.CompareTo(positions[b].X));

        // Walk outward. Track the last index whose dominant bone still matches the root —
        // that's the vertex just inboard of the transition, which is anatomically the seam
        // point. If we never hit a transition (the whole side is one bone), return the most
        // extreme same-bone vertex we saw, i.e. the axis-extremum of the root region.
        int lastRootVertex = anchorIdx;
        foreach (var i in sideCandidates)
        {
            int bone = GetDominantBone(i, boneIndices, boneWeights);
            if (bone < 0) continue; // unweighted vertex — treat as ambiguous, skip
            if (bone != rootBone) return lastRootVertex;
            lastRootVertex = i;
        }
        return lastRootVertex;
    }

    /// <summary>Paired variant of <see cref="FindBoneTransitionX"/>. Joint-Y synchronization for
    /// Mirror-authored underarm-style measurements: each side independently locates its
    /// bone-transition pick, then both sides are snapped onto the average of the two picks' Y
    /// coordinates, so a PointDistance between them measures honest seam-to-seam X-distance
    /// instead of a diagonal across slightly different heights.
    /// <para>Algorithm: (1) run the single-side <see cref="FindBoneTransitionX"/> twice to get
    /// independent left/right picks; (2) compute <c>avgY = (L.Y + R.Y) / 2</c>; (3) on the
    /// requested side, return the most-lateral root-bone vertex within a tight Y-band around
    /// <c>avgY</c>. Y-tolerance is 5% of the box's Y range with a floor of 0.2 NIF units so
    /// even narrow boxes have a real Y window. Falls back to the single-side pick when no
    /// root-bone vertex sits within the Y-band on the requested side (degenerate, but better
    /// than returning null and breaking the dependent measurement).</para></summary>
    private static int? FindPairedBoneTransitionX(OpenTK.Mathematics.Vector3[] positions, int[] boneIndices, float[] boneWeights, in CandidateRegion cand, bool leftSide)
    {
        // Step 1: get each side's unpaired pick.
        int? leftPick = FindBoneTransitionX(positions, boneIndices, boneWeights, in cand, leftSide: true);
        int? rightPick = FindBoneTransitionX(positions, boneIndices, boneWeights, in cand, leftSide: false);
        if (leftPick == null && rightPick == null) return null;
        if (leftPick == null) return leftSide ? null : rightPick;
        if (rightPick == null) return leftSide ? leftPick : null;

        // Step 2: average Y of the two picks. This is the joint Y both sides will be snapped to.
        float avgY = (positions[leftPick.Value].Y + positions[rightPick.Value].Y) * 0.5f;

        // Step 3: identify the root bone (same anchor logic as FindBoneTransitionX). Could be
        // cached out of the sub-calls, but keeping the two passes independent keeps the
        // single-side algorithm self-contained.
        float cx = (cand.Min.X + cand.Max.X) * 0.5f;
        float cy = (cand.Min.Y + cand.Max.Y) * 0.5f;
        float cz = (cand.Min.Z + cand.Max.Z) * 0.5f;
        int anchorIdx = -1;
        float anchorDistSq = float.MaxValue;
        for (int i = 0; i < positions.Length; i++)
        {
            var p = positions[i];
            if (!cand.Contains(i, p)) continue;
            float dx = p.X - cx, dy = p.Y - cy, dz = p.Z - cz;
            float d2 = dx * dx + dy * dy + dz * dz;
            if (d2 < anchorDistSq) { anchorDistSq = d2; anchorIdx = i; }
        }
        if (anchorIdx < 0) return leftSide ? leftPick : rightPick;
        int rootBone = GetDominantBone(anchorIdx, boneIndices, boneWeights);
        if (rootBone < 0) return leftSide ? leftPick : rightPick;

        // Step 4: snap to most-lateral root-bone vertex within the joint Y-band on the
        // requested side. Floor on the tolerance protects narrow boxes — without it, a box
        // with a Y range of e.g. 8 NIF units would have a 0.4-unit window which can be tighter
        // than typical vertex spacing on the back surface and pick nothing.
        float yTolerance = MathF.Max(0.2f, (cand.Max.Y - cand.Min.Y) * 0.05f);
        int bestIdx = -1;
        float bestX = leftSide ? float.MaxValue : float.MinValue;
        for (int i = 0; i < positions.Length; i++)
        {
            var p = positions[i];
            if (!cand.Contains(i, p)) continue;
            if (leftSide ? p.X >= cx : p.X <= cx) continue;
            if (MathF.Abs(p.Y - avgY) > yTolerance) continue;
            if (GetDominantBone(i, boneIndices, boneWeights) != rootBone) continue;

            bool isBest = leftSide ? p.X < bestX : p.X > bestX;
            if (isBest) { bestX = p.X; bestIdx = i; }
        }

        return bestIdx >= 0 ? bestIdx : (leftSide ? leftPick : rightPick);
    }

    /// <summary>Return the bone index with the highest weight among the (up to) four entries
    /// stored for <paramref name="vertexIndex"/>. Returns -1 when every weight is zero.
    /// The 4-per-vertex flat layout matches what NifMeshBuilder writes into SkinningInfo
    /// (and what GlMesh.CpuBoneIndices/CpuBoneWeights surface).</summary>
    private static int GetDominantBone(int vertexIndex, int[] boneIndices, float[] boneWeights)
    {
        int baseIdx = vertexIndex * 4;
        int bestBone = -1;
        float bestWeight = 0f;
        for (int k = 0; k < 4; k++)
        {
            float w = boneWeights[baseIdx + k];
            if (w > bestWeight)
            {
                bestWeight = w;
                bestBone = boneIndices[baseIdx + k];
            }
        }
        return bestBone;
    }

    /// <summary>Find the pair partner for <paramref name="kv"/> within <paramref name="candidates"/>.
    /// A sibling carries the opposite-side pair criterion, the same <see cref="NamedKeyVertex.Strategy"/>,
    /// and the same ShapeName (case-insensitive). For <see cref="KeyVertexStrategy.BoundingBox"/> rows it
    /// must additionally share exact float equality on all six box coordinates; for
    /// <see cref="KeyVertexStrategy.Region"/> rows it must reference the same region
    /// (<see cref="NamedKeyVertex.RegionRefName"/>). Returns null when no match exists. Exact equality is
    /// intentional — pair rows are always authored together from a shared box/region, so any mismatch
    /// indicates a genuinely different selection, not float drift.</summary>
    public static NamedKeyVertex? FindPairSibling(NamedKeyVertex kv, IEnumerable<NamedKeyVertex> candidates)
    {
        if (kv == null || candidates == null) return null;
        if (!IsPairCriterion(kv.Criterion)) return null;
        // Only BoundingBox and Region rows feed the box/member-scanning paired helpers; Explicit rows
        // never reach FindBestInBox, so they can't be a sibling.
        if (kv.Strategy != KeyVertexStrategy.BoundingBox && kv.Strategy != KeyVertexStrategy.Region) return null;
        var partner = PartnerCriterion(kv.Criterion);
        foreach (var other in candidates)
        {
            if (other == null || ReferenceEquals(other, kv)) continue;
            if (other.Strategy != kv.Strategy) continue;
            if (other.Criterion != partner) continue;
            if (!string.Equals(other.ShapeName, kv.ShapeName, StringComparison.OrdinalIgnoreCase)) continue;
            if (kv.Strategy == KeyVertexStrategy.Region)
            {
                // Region siblings share the candidate set by referencing the same region.
                if (!string.Equals(other.RegionRefName, kv.RegionRefName, StringComparison.Ordinal)) continue;
            }
            else
            {
                if (other.BoxMinX != kv.BoxMinX || other.BoxMaxX != kv.BoxMaxX) continue;
                if (other.BoxMinY != kv.BoxMinY || other.BoxMaxY != kv.BoxMaxY) continue;
                if (other.BoxMinZ != kv.BoxMinZ || other.BoxMaxZ != kv.BoxMaxZ) continue;
            }
            return other;
        }
        return null;
    }

    /// <summary>Reduces a vector to a scalar: |X|, |Y|, or |Z| when an axis is given; full 3D length when null.
    /// Used by <see cref="MeasurementKind.RatioDistance"/> to honor per-pair NumeratorAxis / DenominatorAxis,
    /// so a ratio meant as "Z-projection over X-width" computes that instead of mixing axes.</summary>
    public static float AxisOrLength(OpenTK.Mathematics.Vector3 v, MeasurementAxis? axis) => axis switch
    {
        MeasurementAxis.X => Math.Abs(v.X),
        MeasurementAxis.Y => Math.Abs(v.Y),
        MeasurementAxis.Z => Math.Abs(v.Z),
        _ => v.Length,
    };

    /// <summary>Applies a comparator to a measurement value.</summary>
    public static bool Compare(float measurement, MeasurementComparator comparator, float threshold)
    {
        return comparator switch
        {
            MeasurementComparator.LessThan => measurement < threshold,
            MeasurementComparator.LessThanOrEqual => measurement <= threshold,
            MeasurementComparator.GreaterThan => measurement > threshold,
            MeasurementComparator.GreaterThanOrEqual => measurement >= threshold,
            MeasurementComparator.EqualTo => Math.Abs(measurement - threshold) < 1e-6f,
            MeasurementComparator.NotEqualTo => Math.Abs(measurement - threshold) >= 1e-6f,
            _ => false,
        };
    }

    /// <summary>
    /// True when the rule's predicate (DNF: OR of AND-gated condition groups) matches the given
    /// measurement values and (optionally) the running set of already-matched descriptors.
    /// An empty <see cref="MeasurementRule.GroupsORlogic"/> never matches.
    /// <para>
    /// <paramref name="matchedDescriptors"/> is the set of <c>(Category, Value)</c> pairs that
    /// earlier rules in the evaluation order have produced. It feeds
    /// <see cref="MeasurementConditionKind.DescriptorRef"/> conditions; pass null (or an empty
    /// set) for evaluation contexts that don't support aggregator rules (legacy callers, unit
    /// tests). Aggregator rules will simply fail to match in that case, which is the right
    /// behavior — we don't know what fired upstream.
    /// </para>
    /// </summary>
    public static bool RuleMatches(
        MeasurementRule rule,
        IReadOnlyDictionary<string, float> measurements,
        IReadOnlySet<(string Category, string Value)>? matchedDescriptors = null,
        SliderSample? sliders = null)
    {
        if (rule?.GroupsORlogic == null || rule.GroupsORlogic.Count == 0) return false;
        foreach (var group in rule.GroupsORlogic)
        {
            if (group?.ConditionsANDlogic == null || group.ConditionsANDlogic.Count == 0) continue;
            // Per-branch mute: an IsDisabled group is treated as not present, so its
            // conditions don't contribute to the OR. Lets the user toggle branches off
            // during iteration without deleting them (see VM_AndGatedMeasurementGroup.IsDisabled).
            if (group.IsDisabled) continue;
            bool allMatch = true;
            foreach (var cond in group.ConditionsANDlogic)
            {
                if (cond == null) { allMatch = false; break; }
                if (!ConditionMatches(cond, measurements, matchedDescriptors, sliders)) { allMatch = false; break; }
            }
            if (allMatch) return true;
        }
        return false;
    }

    /// <summary>Evaluates a single <see cref="MeasurementCondition"/> against the supplied
    /// measurement values and matched-descriptor set. Branches on
    /// <see cref="MeasurementCondition.Kind"/>: <see cref="MeasurementConditionKind.Measurement"/>
    /// does the threshold compare; <see cref="MeasurementConditionKind.DescriptorRef"/> tests
    /// the matched-descriptor set membership, honoring <see cref="MeasurementCondition.Negate"/>;
    /// <see cref="MeasurementConditionKind.Slider"/> tests a slider value from <paramref name="sliders"/>.</summary>
    public static bool ConditionMatches(
        MeasurementCondition cond,
        IReadOnlyDictionary<string, float> measurements,
        IReadOnlySet<(string Category, string Value)>? matchedDescriptors,
        SliderSample? sliders = null)
    {
        switch (cond.Kind)
        {
            case MeasurementConditionKind.Slider:
                return SliderConditionMatches(cond, sliders);

            case MeasurementConditionKind.DescriptorRef:
                // An aggregator condition with a blank Category or Value is malformed — fail
                // closed (treat as not-matching) so a half-edited rule can't accidentally match
                // everything. The UI prevents this from being saved but keep the runtime
                // strict for hand-edited JSON.
                if (string.IsNullOrEmpty(cond.RefCategory) || string.IsNullOrEmpty(cond.RefValue))
                    return false;
                bool present = matchedDescriptors != null
                    && matchedDescriptors.Contains((cond.RefCategory, cond.RefValue));
                return cond.Negate ? !present : present;

            case MeasurementConditionKind.Measurement:
            default:
                if (string.IsNullOrEmpty(cond.MeasurementName)) return false;
                if (!measurements.TryGetValue(cond.MeasurementName, out float val)) return false;
                return Compare(val, cond.Comparator, cond.Value);
        }
    }

    /// <summary>
    /// Evaluates a <see cref="MeasurementConditionKind.Slider"/> condition. Small / Big / Either read
    /// the authored endpoint values (weight-independent); Interpolated reads the value the slider has
    /// at <see cref="SliderSample.Weight"/>. A slider the preset doesn't set fails the condition, and
    /// so does a null sample (no preset context).
    /// <para>EqualTo / NotEqualTo compare the slider value rounded to the nearest whole number (halves
    /// away from zero): thresholds are authored as whole BodySlide values, while interpolated and some
    /// authored values are fractional. The ordering comparators use the exact value.</para>
    /// </summary>
    public static bool SliderConditionMatches(MeasurementCondition cond, SliderSample? sliders)
    {
        if (string.IsNullOrEmpty(cond?.SliderName) || sliders?.Values == null) return false;
        if (!sliders.Values.TryGetValue(cond.SliderName, out var slider) || slider == null) return false;
        return cond.SliderType switch
        {
            BodySliderType.Small => CompareSlider(slider.Small, cond.Comparator, cond.Value),
            BodySliderType.Big => CompareSlider(slider.Big, cond.Comparator, cond.Value),
            BodySliderType.Either => CompareSlider(slider.Small, cond.Comparator, cond.Value)
                || CompareSlider(slider.Big, cond.Comparator, cond.Value),
            BodySliderType.Interpolated => CompareSlider(InterpolateSliderValue(slider, sliders.Weight), cond.Comparator, cond.Value),
            _ => false,
        };
    }

    /// <summary>The slider value a <see cref="MeasurementConditionKind.Slider"/> condition reads, for
    /// live readouts: the Small, Big or Interpolated value (Either shows the Interpolated value). Null
    /// when the preset doesn't set the slider or there is no sample.</summary>
    public static float? ReadSliderValue(MeasurementCondition cond, SliderSample? sliders)
    {
        if (string.IsNullOrEmpty(cond?.SliderName) || sliders?.Values == null) return null;
        if (!sliders.Values.TryGetValue(cond.SliderName, out var slider) || slider == null) return null;
        return cond.SliderType switch
        {
            BodySliderType.Small => slider.Small,
            BodySliderType.Big => slider.Big,
            _ => InterpolateSliderValue(slider, sliders.Weight),
        };
    }

    private static bool CompareSlider(float sliderValue, MeasurementComparator comparator, float threshold)
    {
        if (comparator == MeasurementComparator.EqualTo || comparator == MeasurementComparator.NotEqualTo)
        {
            sliderValue = (float)Math.Round(sliderValue, MidpointRounding.AwayFromZero);
        }
        return Compare(sliderValue, comparator, threshold);
    }

    /// <summary>
    /// The value a slider has at <paramref name="weight"/> (0-100): the linear blend between its authored
    /// Small (weight 0) and Big (weight 100) values -- the same interpolation the game applies to morphs.
    /// </summary>
    public static float InterpolateSliderValue(BodySlideSlider slider, int weight)
        => slider.Small + (slider.Big - slider.Small) * (weight / 100f);
}
