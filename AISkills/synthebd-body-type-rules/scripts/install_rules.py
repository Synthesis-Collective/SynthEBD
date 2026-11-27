"""Install an approved candidate rule file over a body type's live rule file, safely.

  python install_rules.py <candidate.json> --root "<SynthEBD data folder>" --body-type "CBBE 3BA" --tag waist-v2
  python install_rules.py <candidate.json> --rule-file "<live rule file>.json" --tag waist-v2
  add --check to report what would change and write nothing

Refuses while SynthEBD.exe runs. Backs the live file up as <live>.json.pre-<tag>.bak (never overwriting a
backup), writes the candidate in SynthEBD's formatting with the live file's line endings, re-reads the written
file and checks it parses equal to the candidate. Reports which top-level keys and which categories changed.
Simulate the candidate first (SynthEBD.CLI evaluate --against) and install only what the user approved.
"""
import argparse
import os

import rulefile


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("candidate")
    ap.add_argument("--rule-file", help="the live rule file (default: the body type's active file)")
    ap.add_argument("--root")
    ap.add_argument("--body-type")
    ap.add_argument("--tag", help="backup name: <live>.json.pre-<tag>.bak")
    ap.add_argument("--check", action="store_true")
    a = ap.parse_args()
    rulefile.utf8_stdout()

    live, _ = rulefile.resolve(a)
    cand_path = os.path.abspath(a.candidate)
    if os.path.normcase(cand_path) == os.path.normcase(live):
        raise SystemExit("the candidate is the live file; edit a copy in the work folder")
    if os.path.normcase(os.path.dirname(cand_path)) == os.path.normcase(os.path.dirname(live)):
        raise SystemExit("the candidate sits in the Body Type Rules folder, where SynthEBD would load it as a "
                         "second rule file; keep it in the work folder")
    cand, _ = rulefile.load(cand_path)
    cur, cur_text = rulefile.load(live)
    for k in ("MeasurementProfile", "BodyTypeName"):
        if k not in cand:
            raise SystemExit("candidate has no %s" % k)
    if cand["BodyTypeName"] != cur.get("BodyTypeName"):
        raise SystemExit("candidate body type %r differs from the live file's %r"
                         % (cand["BodyTypeName"], cur.get("BodyTypeName")))

    keys = sorted(k for k in set(cand) | set(cur) if cand.get(k) != cur.get(k))
    prof_keys = sorted(k for k in set(cand["MeasurementProfile"]) | set(cur["MeasurementProfile"])
                       if cand["MeasurementProfile"].get(k) != cur["MeasurementProfile"].get(k))
    a_c, b_c = rulefile.categories(cur["MeasurementProfile"]), rulefile.categories(cand["MeasurementProfile"])
    moved = sorted(c for c in set(a_c) | set(b_c) if (a_c.get(c) or {}).get("hash") != (b_c.get(c) or {}).get("hash"))
    print("live:      %s\ncandidate: %s" % (live, cand_path))
    print("top-level keys changed: %s" % (", ".join(keys) or "none"))
    print("MeasurementProfile keys changed: %s" % (", ".join(prof_keys) or "none"))
    print("categories whose rules changed: %s" % (", ".join(moved) or "none"))
    if "DescriptorDefinitions" in keys:
        print("note: DescriptorDefinitions differ; SynthEBD rewrites them from the descriptor catalog on its next save")
    if not keys:
        print("nothing to install")
        return
    if a.check:
        print("CHECK ONLY (nothing written)")
        return
    if not a.tag:
        raise SystemExit("--tag is required to install (it names the backup)")
    rulefile.refuse_if_running()
    bak = rulefile.backup(live, a.tag)
    rulefile.save(live, cand, cur_text)
    written, _ = rulefile.load(live)
    if written != cand:
        raise SystemExit("MISMATCH: the written file does not parse equal to the candidate -- restore %s" % bak)
    print("installed; backup %s; the written file parses equal to the candidate" % bak)
    if {"KeyVertices", "Regions", "Measurements"} & set(prof_keys):
        print("geometry or measurements changed: re-scan (Match Presets, or SynthEBD.CLI measure)")


if __name__ == "__main__":
    main()
