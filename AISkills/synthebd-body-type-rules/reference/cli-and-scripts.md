# SynthEBD.CLI verbs and the helper scripts

## CLI verbs for body type rules

Run `SynthEBD.CLI.exe` from the SynthEBD install folder, or pass `--synthebd-path <install dir>` /
`--settings-root <dir>` as for the other verbs. Always pass `--json`; stdout is the result, logs go to stderr.
Exit codes: 0 = success / no differences / no lint errors; 1 = findings (labels differ, lint errors, slices
that failed to measure); 2 = fatal. Run `SynthEBD.CLI.exe --help` for the authoritative flag list of the
installed version.

| Verb | Does | Writes |
|---|---|---|
| `measure` | Fills or refreshes the measurement cache the way the editor's Match Presets scan does. It runs that scan in an off-screen window that hosts the real character viewer. Reports slices measured and time taken. | The cache file only |
| `evaluate` | Labels every cached slice with a rule file through the app's own rule engine | Nothing |
| `evaluate --against [<file>]` | Labels with both files on the same cached measurements and lists every slice whose labels differ, by category, old → new | Nothing |
| `lint` | QC checks: dangling references, routes that can never match, conditions on disabled measurements, repeated or implied conditions and repeated routes, measurements, key vertices and regions no rule reads, Left/Right names on the wrong side | Nothing |

Body type rule options:

| Option | Meaning |
|---|---|
| `--body-type <name>` | e.g. `"CBBE 3BA"`. Without `--rule-file`, its active rule file is used. |
| `--rule-file <file>` | A path to a `.json` file (e.g. a candidate in the work folder), or the file name or display name of a file in `Body Type Rules\` |
| `--against [<file>]` | evaluate: compare with this file (default: the body type's active file). Changes read from the `--against` file (old) to `--rule-file` (new). |
| `--cache-from <file>` | evaluate: read this rule file's measurement cache, e.g. the live file's, when evaluating a candidate copy |
| `--respect-manual` | evaluate: apply the presets' Manual annotations as the patcher does. Default: rules alone. |

`evaluate --json` without `--against` prints `{RuleFile, BodyType, CacheFile, SliceCount, Skipped[], Slices[]}`,
where each slice is `{PresetLabel, Gender, Weight, Labels: {category: [values]}, UnevaluableCategories[]}`.
**Save it to a file** in the work folder; the scripts below read it.

With `--against` it prints `{ComparedSlices, DifferingSlices, OnlyInRuleFile[], OnlyInAgainstFile[], Changes[]}`,
where each change is `{Category, Old, New, Count, Slices[]}`. This is the corpus effect you show the user.

A category that got no value is absent from `Labels`. `UnevaluableCategories` lists categories whose rules need
a measurement that isn't cached; they get nothing, not even their default.

### Run it through the mod manager

SynthEBD only sees the files the user's mod manager shows it. The BodySlide presets and the Zeroed Sliders body
are usually installed as mods, so **`measure` and `evaluate` must be started through the mod manager**, the
same way the user starts SynthEBD: in Mod Organizer 2, as an executable added to MO2 and run with the same
profile. Started from a plain terminal, the CLI can't see those files. It then skips most presets, or measures
them on whatever body sits in the game folder, which is the wrong shape. That error is silent, and every rule
fitted to those numbers is wrong. Ask the user how they launch SynthEBD if it isn't clear.

- MO2 runs one instance at a time, so close any other MO2 instance before launching through it.
- The warning sign is `Skipped[].Reason`. Thousands of "preset not installed" means the CLI ran outside the
  mod manager. "Preset sliders changed since it was measured" means the presets differ from the ones the cache
  was measured from: another mod manager profile, or presets edited since. Re-scan before fitting if many
  slices are skipped.

`lint --json` prints `{ErrorCount, WarningCount, InfoCount, Findings[]}`, each finding
`{Code, Severity, Subject, Message}`. Act on `Code` and `Subject`, not on the wording of `Message`.
- **Errors**, which must be zero before installing: `DuplicateName`, `DanglingKeyVertex`, `DanglingRegion`,
  `DanglingMeasurement`, `DanglingDescriptor`, `UnknownSlider`, `ConditionOnDisabledMeasurement`, `ImpossibleRoute`.
- **Warnings**, which are the QC pass worklist: `EmptyRoute`, `RepeatedCondition`, `ImpliedCondition`,
  `RepeatedRoute`, `UnreadEnabledMeasurement`, `UnreadMeasurement`, `UnreadKeyVertex`, `UnreadRegion`,
  `SideContradiction`.
- **Info**: `DescriptorOnlyFromManual`, `SideUnchecked`.

## Helper scripts (`scripts/`, Python 3, standard library only)

Run them with the full path to the script. `--root` is the SynthEBD data folder (the one holding
`Body Type Rules` and `Settings`).

| Script | Use |
|---|---|
| `rule_hashes.py` | Per-category rule count and content hash, the approval order (leaves first) and drift against a baseline of approved hashes. `--approve <categories>` records an approval the user gave. |
| `install_rules.py` | Install an approved candidate over the live file: refuses while SynthEBD runs, backs up as `.pre-<tag>.bak`, writes in SynthEBD's formatting, verifies, reports what changed. `--check` writes nothing. |
| `make_worklist.py` | Fresh worklist (`preset \| weight \| note`) plus a key file. Blocks: per label, random, near a cut, a ladder along a measurement, controls. |
| `score_verdicts.py` | Verdict exports vs the rules' labels (and a candidate's): agreement, read → rules table, disagreements as `preset@weight`, reads a candidate fixes or breaks. `--tags` for tag-set categories. |
| `rulefile.py` | Shared library: finding the active file, SynthEBD-format load/save (byte-identical round trip), backups, the running check, category hashes, loaders for the cache, `evaluate` output, verdicts and worklists. Import it in your own edit scripts. |

A typical round for one category:

```text
SynthEBD.CLI.exe evaluate --body-type "CBBE 3BA" --json > work\live_eval.json
python scripts\make_worklist.py --cache "<cache>" --labels work\live_eval.json --category Waist ^
    --out work\waist_review3.txt --exclude work\waist_verdicts*.json ^
    --random 6 --near "Waist to Butt Width" 0.69 0.03 10 --controls 4
   (user judges it in the Annotation Panel and exports work\waist_review3_verdicts.json)
python scripts\score_verdicts.py --category Waist --verdicts work\waist_verdicts.json work\waist_review3_verdicts.json ^
    --labels work\live_eval.json
   (discuss disagreements; write work\cand.json with an edit script that uses rulefile.load / save)
SynthEBD.CLI.exe evaluate --rule-file work\cand.json --cache-from "CBBE 3BA" --json > work\cand_eval.json
SynthEBD.CLI.exe evaluate --rule-file work\cand.json --against --cache-from "CBBE 3BA" --json
python scripts\score_verdicts.py ... --labels work\live_eval.json --candidate work\cand_eval.json
   (propose; on approval, with SynthEBD closed:)
python scripts\install_rules.py work\cand.json --root "<SynthEBD data folder>" --body-type "CBBE 3BA" --tag waist-v3
```

Write your own edit scripts to files in the work folder (not shell heredocs), load and save through
`rulefile.py`, and locate rules by (Category, Value, Gender).

## Reducing permission prompts

As with the texture skill, the user can allow `Bash(python:*)` and the CLI by its absolute path in their agent's
settings. Invoke the CLI by that absolute path as the first token.
