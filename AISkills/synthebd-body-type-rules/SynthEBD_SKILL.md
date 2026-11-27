---
name: synthebd-body-type-rules
description: Author, refine, check and approve a SynthEBD body type rule file (the Auto-Annotation "Label by Measurements" rules that give every BodySlide preset body-shape descriptors such as Build, Waist or BustSize) for a Skyrim body type such as CBBE 3BA. Use when the user wants a new rule file built from scratch, a category added or re-fitted, their judgements of preset bodies turned into rules, or a rule file cleaned up for sharing.
---

# SynthEBD Body Type Rules

SynthEBD can label every BodySlide preset with **body-shape descriptors** (`Build: Curvy`, `Waist: Pinched`,
`BustSize: Large`, ...), and asset packs and BodyGen configs use those labels to pick textures and bodies
that suit each NPC. Labelling by hand stops working after a few hundred presets, so a **body type rule file**
labels them automatically. It measures each preset's deformed body mesh and runs rules over those numbers.

One rule file covers one body type (one mesh family, e.g. CBBE 3BA). It holds:

- **key vertices**: named points on the body;
- **regions**: named boxes of skin;
- **measurements**: numbers computed from those points and regions on every preset at every weight;
- **rules**: AND/OR conditions on those numbers, or on other categories' labels, that assign a descriptor value.

## Your role

The rule engine, the mesh measurement and the annotation tools already exist in SynthEBD. **What a rule file
needs from you is judgement and discipline, not code.** The user owns the vocabulary and the eye: what
"Curvy" means, and whether a body looks it. You:

1. turn the user's own descriptions into draft rules;
2. build review lists that let the user judge bodies efficiently and without bias;
3. compare each read with the rules, with earlier reads and with near-identical bodies, and discuss the
   disagreements before treating any read as final;
4. propose rule changes **with their score and their effect on the whole preset corpus**, and apply them only
   when the user says so;
5. keep every edit safe: back up, never write while SynthEBD is open, verify the written file, and track
   approvals so that later drift shows.

Statuses are the user's call. Never mark a category approved yourself.

## Prerequisites

- **A locally running agent** with access to the user's files and the ability to run programs on their
  Windows PC (Claude Code, Codex CLI, Gemini CLI or similar). A cloud chat cannot see the rule file, the
  measurement cache or SynthEBD.CLI. If that is where you are, stop and tell the user to switch.
- **SynthEBD with `SynthEBD.CLI.exe`** that has the body type rule verbs `measure`, `evaluate` and `lint`
  (check with `SynthEBD.CLI.exe --help`). Always pass `--json` and parse stdout; logs go to stderr. See
  `reference/cli-and-scripts.md`.
- **A "Zeroed Sliders" build of the body** (BodySlide: the body built with every slider at 0, plus Build
  Morphs, so a `.tri` file sits beside the `.nif`), winning the conflict in the mod manager. Every key vertex
  and region is defined on that zeroed mesh. A body built from a non-zero preset gives wrong geometry, and
  SynthEBD's base-mesh anchor check refuses to scan on a body other than the profile's own.
- **The user's BodySlide presets installed** (the corpus). A rule file is fitted to the presets the user has.
  More variety gives better rules.
- **Python 3** (standard library only) for the helper scripts in `scripts/`.

## The workflow (a new rule file)

Ask the user up front for a **work folder** (for worklists, verdict files and candidate rule files) and confirm
the SynthEBD install and body type. Never put work files inside `Body Type Rules\`: SynthEBD loads every
`*.json` in that folder as a rule file.

1. **Vocabulary first** (`reference/rule-file-format.md`, "Categories"). With the user, list the categories
   and their values in plain words before any geometry. For each category decide:
   - single-choice (values exclude each other) or a tag set (several values can apply);
   - the default for bodies no rule matches;
   - whether it is a **leaf** (measured directly), an **aggregator** (built from other categories' labels,
     e.g. Build) or a **rules-only helper** (hidden from distribution).
   Ask the user how they judge each value *by eye*, step by step. Those descriptions become the first rules.
   Create the descriptors in the app's descriptor catalog (the Rules tab's Descriptor catalog).
2. **Geometry** (`reference/geometry-and-measurements.md`). The user creates the profile (Auto-Annotation
   editor, **Create Profile**) and places key vertices and regions on the zeroed body in the editor. You
   suggest which landmarks each value needs, and you can add exact Coordinate key vertices from the user's
   picks. Use plain-English Title Case names; Left/Right mean the **NPC's own** side.
3. **Measurements.** One measurement per visual cue the user named. Prefer ratios of similar-sized lengths,
   so overall body size cancels. Name every measurement for what it reads ("Waist to Hip").
4. **Scan.** `SynthEBD.CLI.exe measure` (or the editor's Match Presets tab, **Scan All Presets**) measures
   every preset at every weight slot into the measurement cache. Check that the scan finished and that the
   cache belongs to one base body.
5. **Draft rules from the descriptions**, then `evaluate` them on every cached slice. Show the user how many
   bodies each value gets and a few examples, then refine (step 6).
6. **Review loop** (`reference/judging-and-fitting.md`), one category at a time, leaves before aggregators:
   - a **non-blind worklist** of fresh presets (`scripts/make_worklist.py`): the driving numbers are shown,
     the calls and earlier reads are not, bodies named as `preset@weight`;
   - the user judges it in the Annotation Panel (Label-then-Suggest) and pastes back the exported verdicts;
   - **compare before saving**: every read that disagrees with the rules, with a pending proposal, or with an
     earlier read of a near-identical body is discussed first;
   - **propose** a change with its score on the judged reads and its corpus effect (`evaluate --against`:
     which bodies move, from which label to which). Apply nothing until the user says so.
7. **Install an approved change** (`reference/safe-editing-and-approval.md`). SynthEBD must be closed.
   Back up, write, and verify that the written file labels every slice exactly like the candidate you showed.
   If a measurement, key vertex or region changed, the user re-scans.
8. **Spot-check and approve.** The user checks the category in the app (Show Spread, Show Sample, Preview)
   and approves it. Record the category's content hash (`scripts/rule_hashes.py`), so that any later edit
   shows as drift. Re-check aggregators whenever a leaf they read changes.
9. **QC before sharing** (`reference/safe-editing-and-approval.md`, "QC pass"):
   - `lint` is clean;
   - names are consistent;
   - unused measurements are disabled;
   - dead or switched-off branches are deleted;
   - descriptions are in plain language;
   - the labels are verified unchanged on every slice.

Expect this to take a long time: the reference CBBE 3BA file took months, about 17 categories and many review
rounds. Work one category, and one open item, at a time.

## Questions to ask the user — checklist

| When | Ask |
|---|---|
| Before starting | Where should the work folder live? Which SynthEBD install and body type? Is a Zeroed Sliders build of the body installed and winning? |
| Vocabulary | Which categories and values? Single-choice or tag set? Default value? Which categories are built from others? |
| Each value | "How do you tell it by eye?" Their order of checks becomes the rule's structure. |
| A cue with no measurement | Is it worth a new key vertex or region? (They place it; you propose where.) |
| Verdicts disagree with the rules | Walk through each: which rule fired and why. Re-look, keep the read, or change the rule? |
| A proposal is ready | Show the score and the movers. Apply it? |
| Before a write | Is SynthEBD closed? |
| After a spot-check | Approve the category? (Theirs to say.) |
| Before sharing | Any names, descriptions or presets that should change for a public audience? |

## Reference files

- `reference/rule-file-format.md`: the rule file JSON, categories and defaults, conditions, rules-only
  helpers, linked branches, the measurement cache and what invalidates it.
- `reference/geometry-and-measurements.md`: the zeroed mesh and its axes, key vertex strategies, regions,
  every measurement kind, naming and side conventions, choosing measurements that survive.
- `reference/judging-and-fitting.md`: worklists, the Annotation Panel, comparing reads, label noise,
  placing cuts, overfitting checks, aggregators.
- `reference/safe-editing-and-approval.md`: the edit procedure, backups, verifying a write, approval and
  drift, the QC pass.
- `reference/cli-and-scripts.md`: the CLI verbs and the helper scripts.

## Hard rules

- **Never write a rule file while SynthEBD is running.** It writes its in-memory state back and overwrites
  your edit. Back up first; edit only the body type's **active** rule file.
- **Apply nothing without an explicit go-ahead** for that specific change. "Don't implement yet", "not yet"
  and "these aren't final verdicts" mean discuss and simulate only.
- **Every edit is simulated on every cached slice before it is written, and verified after.** Report the
  movers; never claim a state you did not check.
- **Statuses and approvals are the user's.** You record them; you never set them.
- **Discuss disagreeing reads before saving them as final.** The user's eye is the reference, but it is noisy;
  a read can be an anchoring slip. Never tune past the noise ceiling (`reference/judging-and-fitting.md`).
- **Aggregators read leaves.** A category built from others uses their labels (DescriptorRef conditions),
  not its own copy of their measurements at different cuts.
- **Plain-language descriptions.** Rule and branch descriptions say what body trait they capture. No
  version tags, ticket numbers or edit history.
- Trust the local code, the rule file and these references over web sources.
