# Body type rule file format

A rule file is `<SynthEBD root>\Body Type Rules\<name>.json`. It is UTF-8 without a BOM, uses CRLF line
endings and a 2-space indent, and is written by SynthEBD with Newtonsoft.Json. Enums are stored as strings.

## Which file is used

A body type can have several rule files (the editor's Duplicate makes a copy). SynthEBD uses only the
**active** one: the file named in `OBodySettings.json` → `SelectedRuleFileByBodyType[<body type>]`, chosen in
the OBody **Misc** menu. If none is named, it uses the first file for that body type ordered by display name,
then by file name. Editing a file that isn't active changes nothing the app shows.

SynthEBD loads **every** `*.json` in `Body Type Rules\`. Never leave a copy, an extract or a backup ending in
`.json` there. Name backups `<file>.json.pre-<step>.bak`.

## Top level

| Key | Contents |
|---|---|
| `Version` | Integer. Lets a shipped default tell a user's copy that it is newer. |
| `Name` | Display name in the Misc menu's rule file picker. |
| `BodyTypeName` | The body type, e.g. `CBBE 3BA`. |
| `MeasurementProfile` | Everything you edit: geometry, measurements, rules, defaults. |
| `DescriptorDefinitions` | Definitions of every descriptor the rules use. **SynthEBD rewrites this on save** from the user's descriptor catalog; don't hand-edit it. |

Older files may also hold `SliderRules` (the legacy Label by Sliders rules). SynthEBD folds them into
Slider-kind conditions on load and doesn't write them back.

Not in the rule file but in `Settings\OBodySettings.json`:
- the descriptor catalog (`TemplateDescriptors`);
- worklist verdicts (`PresetAnnotations`, each tagged with `BodyTypeName`);
- annotator preferences.

## MeasurementProfile

| Key | Contents |
|---|---|
| `Id`, `Name`, `BodyTypeName` | The profile's identity. `Name` also names the measurement cache file; renaming the profile starts a new cache. |
| `Fingerprint` | Vertex counts per mesh shape, e.g. `{"3BA": 18436}`; warns when a body with a different topology is loaded. |
| `BaseMeshAnchors` | Hidden reference vertices (positions at weight 0 and 100) on the body the profile was built on. Checked before every scan, so that a scan on a different base body is caught. |
| `KeyVertices`, `Regions`, `Measurements` | Geometry and numbers; see `geometry-and-measurements.md`. |
| `Rules` | List of rules (below). |
| `DefaultDescriptorValuesByCategory` | `{category: value}`; the value a category gets when none of its rules match. |

## Categories and values

A **descriptor** is a `Category: Value` pair. It must exist in the descriptor catalog, or it is an "orphan":
it doesn't show in the Rules tree and can't be picked. Create categories and values in the app first, then
write rules for them.

- **Single-choice vs tag set.** The engine adds every value whose rule matches. A category is single-choice
  only if its rules exclude each other, usually with a `!Category:Value` reference to the sibling.
  Otherwise several values can apply (a tag set, e.g. ExtremeShape: Chest + Butt). Decide which one each
  category is, and enforce it.
- **Default.** A category's default applies only when no rule in that category matched. A category without
  a default gets nothing. A real "middle" value (e.g. Build: Medium) is better as its own rule
  ("none of Slight, Curvy, Chubby, Powerful") than left to the default, because a rule is visible and testable.
- **Rules-only helpers.** A definition with `"IsRulesOnly": true` is hidden from distribution pickers (asset
  packs, BodyGen) but can still be labelled and referenced by rules. Use it for intermediate categories that
  only feed other rules (in the 3BA file: ArmSize, ThighSize, ShoulderWidth, ShoulderMorph, BicepBulge).
- **Leaves and aggregators.** A leaf is measured directly. An aggregator (e.g. Build) combines leaves' labels
  through DescriptorRef conditions. Rules run in dependency order, so leaves are labelled first.

## Rules

```json
{
  "Id": "…32 hex…",
  "Descriptor": { "Category": "Waist", "Value": "Flat" },
  "GroupsORlogic": [
    {
      "ConditionsANDlogic": [
        { "Kind": "Measurement", "MeasurementName": "Waist to Butt Width",
          "Comparator": "GreaterThanOrEqual", "Value": 0.69,
          "RefCategory": "", "RefValue": "", "Negate": false,
          "SliderName": "", "SliderType": "Interpolated" }
      ],
      "IsDisabled": false,
      "Description": "Waist nearly as wide as the body at butt level."
    }
  ],
  "IsDraft": false,
  "Gender": "Either",
  "Description": "Flat waist: a straight waist that is barely narrower than the body at butt level."
}
```

- **Groups are OR'd; conditions inside a group are AND'd.** A rule with an empty group list never matches
  (but a category default still applies).
- **`Comparator`**: `LessThan`, `LessThanOrEqual`, `GreaterThan`, `GreaterThanOrEqual`, `EqualTo`, `NotEqualTo`.
- **Condition kinds**:
  - `Measurement`: `MeasurementName`, `Comparator`, `Value`. A condition on a disabled measurement never
    matches (the editor shows it amber).
  - `DescriptorRef`: `RefCategory`, `RefValue`, and `Negate` (true = "must NOT have this label"). Negation
    exists only here, so "NOT (A AND B)" needs De Morgan splitting into separate groups.
  - `Slider`: `SliderName`, `SliderType` (`Small`, `Big`, `Either`, or `Interpolated` = the value blended at
    the slot's weight), `Comparator`, `Value`. A preset without that slider fails the condition. Use it only
    for a trait no measurement can see (e.g. visible ab definition, which is mostly normal-map detail).
- **`Gender`**: `Either`, `Male` or `Female`. Male and Female rules fire only when the caller knows the preset's
  gender.
- **`IsDraft`**: draft rules are evaluated in the editor for calibration and ignored by real labelling.
- **`IsDisabled`** (per group) mutes a branch, but disabled branches still feed the editor's match-strength
  badge. Delete a superseded branch rather than muting it.
- **Ids** repeat across categories and profiles. Find a rule by (Category, Value, Gender), never by Id.
- **Descriptions** (rule and group) are user-facing: plain language about the body trait. No version tags,
  decision numbers or edit history.

### Linked branches

OR across *some* conditions only can be written as separate groups that repeat the shared conditions.
When two branches or two rules are intentional copies, for example "Very Protruding" = each "Protruding"
route plus one deeper cut, say so in both descriptions ("Linked: … change both together"). Then nobody edits
one copy without the other.

### Traps

- **Enumerating a category's values.** A branch gated on `[Category:A] OR [Category:B]` silently goes dead
  for a value added later. Cover every value, or gate on a measurement instead. After any taxonomy change,
  re-check every rule that refers to that category.
- **Mutually exclusive levels.** When levels such as Protruding / Very Protruding must not both apply, the
  lower level carries `!Very Protruding`, and every rule that reads the lower level is re-checked.

## The measurement cache

`<SynthEBD root>\Settings\MeasurementCache\<profile name>.measurement_cache.json`:

```text
MeshSnapshots[<body type>]: BodyMeshHash, MeasurementFingerprints {name: hash},
  Entries[]: PresetLabel, Gender, Weight (0/25/50/75/100), PresetSliderHash,
             Measurements {name: {Value, Fp}}
```

One entry is one **slice** (preset × weight). A typical corpus is 20,000+ slices.

- **Rule edits never invalidate the cache.** Re-labelling is instant.
- A measurement's fingerprint covers its definition plus the key vertices and regions it reads, **including
  their names**. Editing or renaming any of them re-measures that measurement on the next scan. The editor
  carries cached values along when you rename a *measurement* in the UI, but not when you rename a vertex or
  region.
- A **new** measurement is a partial fill: the scan computes only that measurement.
- `Enabled` is not in the fingerprint. A disabled measurement isn't cached, unless an enabled
  `MeasurementRatio` reads it; then it is computed on the fly and only the ratio is cached.
- A preset whose sliders changed is re-measured. A body mesh change clears the snapshot.
- **Labels are computed on demand and never stored.** Only Manual labels persist, and a Manual label wins over
  the rules for its (weight slot, category). A category that needs an uncached measurement gets nothing, not
  even its default, so keep the cache current.
- To start over, use the Match Presets tab's **Purge**, then **Scan All Presets** (or `measure`). Purge
  when a region edit was made outside the editor, or when the cache may hold rows from a different base body.
