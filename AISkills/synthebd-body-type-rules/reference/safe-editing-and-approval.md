# Editing safely, approval and the QC pass

## Who writes the rule file

SynthEBD writes the rule file whenever its in-memory state differs from what it loaded, and
`OBodySettings.json` on every exit. **An edit made while SynthEBD is running is overwritten.** The user may
also be editing in the app, or another agent session may be editing the same file. So:

- **Check SynthEBD is closed** before every write (`tasklist /FI "IMAGENAME eq SynthEBD.exe"`; the scripts
  refuse while it runs). Ask before launching the app yourself.
- **Re-read the file right before writing.** Never write from a copy loaded earlier in the session.
- **Edit only the active rule file** for the body type (`rule-file-format.md`, "Which file is used").

## The edit procedure

1. **Make a candidate.** Copy the active rule file into the work folder (outside `Body Type Rules\`) and edit
   the copy. Use a short Python script over the parsed JSON, so the change is exact and repeatable; keep the
   script in the work folder as the record of the change. Locate rules by (Category, Value, Gender), never by
   Id. Write with `scripts/rulefile.py`'s `save()`, which keeps SynthEBD's own formatting (2-space indent,
   CRLF, no BOM, Newtonsoft number style), so the diff shows only your change.
2. **Lint it**: `SynthEBD.CLI.exe lint --rule-file <candidate> --json`. No new errors: dangling references,
   impossible routes, conditions on disabled measurements.
3. **Simulate it on every slice**:
   `SynthEBD.CLI.exe evaluate --rule-file <candidate> --against --cache-from <active file> --json`. This lists
   every slice whose labels differ from the live file. The movers must be exactly the ones you intend. A
   rename-only or cleanup edit must move **nothing**.
4. **Show the user** the proposal (`judging-and-fitting.md`, "Proposing a change") and wait for approval.
5. **Install** with `scripts/install_rules.py <candidate> --body-type "<body type>" --tag <step>`. It refuses
   while SynthEBD runs, backs up the live file as `<file>.json.pre-<step>.bak` (never overwriting an existing
   backup), writes the candidate, and reports which top-level keys changed.
6. **Verify the write.** `install_rules.py` re-reads the written file and checks it parses equal to the
   candidate. Then run `lint` and `evaluate --against <backup copy>` on the live file: the movers must be the
   ones you showed the user (copy the `.bak` to a `.json` in the work folder to pass it). Report the result
   plainly. If anything differs, restore from the backup and say so.
7. If a measurement, key vertex or region changed, ask the user to re-scan (Match Presets, or `measure`).

Never re-type a rule file by hand, and never use `sed`-style replacements on it: these rewrite line endings
and break string escaping. If the user also edits in the app, have them save and close it before you start.

### Restoring

The newest `.pre-<step>.bak` is a full copy of the file before that step. To undo, close SynthEBD and copy the
backup back over the rule file, renamed to `.json`. Check the restored file's category hashes against the
baseline (below).

## Approval and drift

Approval is per category. Only the user approves. Record an approval as the category's **content hash** at the
moment of approval, so that any later change shows up:

```text
python scripts/rule_hashes.py --rule-file "<rule file>"                          # counts, hashes, approval order
python scripts/rule_hashes.py --rule-file "<rule file>" --baseline approvals.json  # flags drift
python scripts/rule_hashes.py --rule-file "<rule file>" --baseline approvals.json --approve Waist Arms
```

- The hash covers the category's rules and its default. It ignores descriptions, rule order and fields the app
  adds on save, such as a missing `IsDisabled` filled in as false. So editing a description is not drift,
  while any change to a condition, a value or the default is.
- **Approve leaves first, aggregators last.** `rule_hashes.py` prints the dependency tiers from the
  DescriptorRef conditions. When a leaf changes, re-check every category above it before re-approving.
- **Drift that isn't a logic change** (an app save that normalised a field) is possible. Before calling drift
  real, replay the edit onto the backup and compare field by field.
- A rename that changes no label still changes hashes. With the user's OK, re-stamp the approval and note that
  it was a rename only.

Keep the approval log in the work folder: one line per approval or re-stamp, with the date, the category, the
hash and the reason. Statuses the user may use: Draft, Review, Approved, Provisional, Drift.

## QC pass before sharing a rule file

Run this before a rule file is shared or shipped. Do every item as one candidate and verify it moves **no
label on any slice**.

1. `lint` is clean.
2. **Names**: plain English Title Case; Left/Right are the NPC's side (check against X: +X is the NPC's
   right); Front/Rear spelled out; consistent spelling across key vertices, regions and measurements.
3. **Unused items**: list measurements, key vertices and regions that no enabled rule reads, directly or
   through a ratio or a Region key vertex. Disable unused measurements. Ask the user before deleting anything.
4. **Dead logic**: delete switched-off (`IsDisabled`) branches and rules no longer wanted, routes that can
   never match (contradictory bounds such as `≥ 0.8` AND `≤ 0.71`), repeated routes, exact repeat conditions
   and bounds implied by a tighter one. Don't delete a rule with no groups whose value is the category default.
5. **Descriptions**: present on every rule and branch, plain language, no history. Linked copies say they are
   linked.
6. **Records**: clear third-party preset names from regions' `DefiningPresetLabel`, keeping `DefiningWeight`.
7. **Re-scan**: renames change fingerprints, so the cache re-measures. Afterwards, check that the new cache
   holds the same values under the new names and that no label changed.
8. **Re-stamp approvals** with the user's OK.

## Line endings and tooling hygiene

- Rule files are CRLF. Write scripts to files with the editor tools, then run them. Shell heredocs mangle
  Windows paths (`\a`, `\n`), and long ones get truncated.
- Run Python directly, not through PowerShell string escaping.
