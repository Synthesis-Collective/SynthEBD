# Judging bodies and fitting rules

The user's eye is the reference for every label, but it is a noisy instrument. This file is about getting good
reads from it and turning them into rules without fitting the noise.

## Rules first, then review

Don't start with a blind labelling marathon. Ask the user how they judge each value, draft rules from that,
and then show **non-blind** review lists: each body with the numbers that drive its call. After the user
judges, compare with the rules and ask about each disagreement: which calls look wrong, and why. The user's explanations of disagreements are the most valuable input: each one
is a hypothesis for a condition or a measurement. Test it numerically, and say so honestly when it fails.

Work **one category at a time**, leaves before aggregators.

## Worklists

A worklist is a plain text file the Annotation queue loads with **Sampling = List**:

```text
# Is the waist flat? Judge as Waist. Numbers are measurements at that weight; calls are not shown.
Some Preset Name | 50 | Waist to Butt Width 0.684
Another Preset | 100 | Waist to Butt Width 0.702
```

- One line per slice: `preset | weight | note`. Always write the `|` separators, because many preset names end
  in a digit. Lines starting with `#` are comments.
- Name bodies as **`preset@weight`** in everything you say. Never say "row N": the panel re-sorts and wraps.
- **Fresh presets**: nothing already judged in this category, one preset per name family (e.g. `Body v1` and
  `Body v1.1`), and no alias of a judged body. Alias families have identical measurements, and the export's
  `Aliases` field lists them.
- If the user wants certain presets kept off their lists, put the words or phrases in an avoid file in the
  work folder (one per line) and pass it with `--avoid`.
- **Show the driving numbers, not the calls and never the earlier reads.** An earlier-read column biases the
  re-read. The user can reveal the rules' calls in the Panel (Show verdicts) after judging, and you discuss
  them afterwards ("rules first, then review" means the rules exist and are discussed, not that the list
  prints them).
- Keep the answer key in a separate file (`<list>_key.json`), never in the list.
- Use one list per value or per cut, not one list for the whole category: e.g. a walk from mild to extreme
  along the measurement under test, two presets per step. Put any blind random block first.
- Mix two kinds of rows, because each alone misleads:
  - **boundary rows** pin a cut: both sides of every cut;
  - **random rows** measure the real error rate. Draw them uniformly within each proposed label.
- Include **controls**: bodies that should not move.
- Use a fixed random seed and record it in the header. Never subsample the cache by stride: slices come in
  runs of 5 weights per preset, so a stride picks one weight.

`scripts/make_worklist.py` writes lists in this format.

## The Annotation tools

- **Label-then-Suggest** (Auto-Annotation editor) hosts the annotation queue. Set the target Category and
  load the list.
- The **Annotation Panel** shows a grid of bodies sorted by a chosen measurement. Captions are blind by
  default; **Show values** and **Show verdicts** reveal the metric and the rules' labels. Value buttons save
  each verdict immediately. Free-sort mode lets the user drag bodies into order by eye. The camera is fixed,
  so size differences stay visible. Use the Panel for continuum categories, where comparing neighbours keeps
  the user's standard from drifting.
- **Copy Verdicts / export** gives JSON with `Profile`, `Category`, `Policy`, `Seed` and `Rows`; each row has
  `Preset`, `Weight`, `Value` / `Values` and `Aliases`. Bank it in a verdict file in the work folder.
  - Untagged rows count as "no" when the user is "only tagging extremes".
  - A row with two values means "borderline, either is fine": store the first as primary and the second as an
    alternative.
- Judge projection categories (bust size, butt depth) in 3D, turning the body, not from a flat view. Judge
  muscle tone with normal-map detail turned off: textures add or hide definition that the mesh doesn't have.

## Compare reads before saving them

Before saving any returned read as final, compare it with:
1. the live rules;
2. any pending proposal;
3. earlier reads of the same or near-identical bodies.

For each disagreement, say which rule or branch fired and why, and let the user explain what they see. Then
either the user re-looks, the read stands and becomes evidence for a rule change, or the disagreement is
recorded as a known miss. Put disagreements you can neither fix nor explain in a table, with what is wrong
about each one, so the user can re-look quickly.

Common causes:
- **Overlooked tags.** When judging many values at once, the user misses some: most "rule fired, user didn't
  tag" disagreements are this.
- **Anchoring.** A first read anchored on the wrong cue, e.g. judging the waist by the hips. Offer to re-judge
  rather than fit stale reads.
- **Drift.** The user's standard moves between sessions. Treat only the last 2–3 lists as current, unless the
  user says older ones still hold.
- **Occlusion and unrealistic bodies.** Low-signal reads; flag them rather than fit them.

## Label noise sets the ceiling

Re-serve a few judged bodies unannounced to measure how often the user disagrees with themselves. In the
reference file that was about 7% on belly categories. **Don't tune a rule past that ceiling**: below it you
fit noise. Near-identical bodies sometimes get opposite reads, and no cut can split them. Accept them and
record them as known misses.

## Fitting cuts

- Collapse alias families to one observation before fitting.
- For each value, find the measurement that separates the reads (error counts, AUC). Confirm it with
  split-half or leave-one-out checks, and permutation-test any "best single measurement" result.
- **Place the cut in the gap between anchor bodies**: the nearest judged body below and above the cut. Record
  both anchors, so the cut stays meaningful.
- When two cuts tie, prefer the one that tags fewer bodies if the value is for extremes, and errors that are
  misses rather than tags on bodies the user called normal.
- **A fit scored on the rows it was fitted on is not a test.** Report in-sample agreement as in-sample, and
  confirm on a fresh list that probes each cut from both sides.
- A new **value** can beat a new measurement: a value of its own for wide shoulders, say, stops them from
  being credited to a pinched waist.

## Proposing a change

Present every proposal before applying anything:
1. what changes, in plain words, plus the exact condition edits;
2. its score on the judged reads, compared with the live rules, e.g. 172/210 → 181/210;
3. its corpus effect from `SynthEBD.CLI.exe evaluate --rule-file <candidate> --against --json`: how many
   slices change in each category, old label → new label, with a few named examples (`preset@weight`) the
   user can look at;
4. the effect on dependent categories: an aggregator moves when a leaf it reads moves.

Then wait. "Apply it" is approval for that change. Approving a change isn't approving the category.

## Aggregators (e.g. Build)

- An aggregator reads leaf categories' **labels** (DescriptorRef), never re-derives a measured trait at its own
  cut. If no leaf measures a trait the aggregator needs, add a leaf, a rules-only helper, or as a last resort
  a Slider condition, and ask the user first.
- Write the taxonomy down with the user: which values exclude each other, which stack, and which imply
  others. The reference Build: frames Slight, Medium, Curvy and Powerful exclude each other; Athletic and
  Exaggerated stack on a frame; Athletic excludes Powerful.
- Change leaves first, then re-simulate the aggregators. Fitting Build before its leaves are settled wastes
  reads.

## After a change is installed

If a measurement, key vertex or region changed, the user re-scans: a new measurement is a partial fill. Then
confirm in the app: the app's cached values should equal any offline prediction, and per-verdict agreement
should match the proposal. The user spot-checks with **Show Spread** (per value: min / median / max
representatives) and **Show Sample**. These are the pre-approval checks.
