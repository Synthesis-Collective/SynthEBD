"""Per-category rule counts and content hashes of a body type rule file, the approval order, and drift
against a baseline of approved hashes. Read-only unless --approve is given.

  python rule_hashes.py --rule-file "<rule file>.json"
  python rule_hashes.py --root "<SynthEBD data folder>" --body-type "CBBE 3BA"
  python rule_hashes.py ... --baseline approvals.json                 # flag drift on approved categories
  python rule_hashes.py ... --baseline approvals.json --approve Waist Arms --note "after the Show Spread pass"

--approve records the named categories' current hashes as approved in the baseline file (created if missing)
and appends a line to <baseline>.log. Use it only when the user has approved those categories.
The hash ignores descriptions, rule order and fields SynthEBD adds on save; any change to a condition, a
value, a gender or the category default changes it.
"""
import argparse
import datetime
import json
import os

import rulefile


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--rule-file")
    ap.add_argument("--root")
    ap.add_argument("--body-type")
    ap.add_argument("--baseline", help="JSON file of approved hashes {category: {hash, count, status, date, note}}")
    ap.add_argument("--approve", nargs="+", metavar="CATEGORY")
    ap.add_argument("--status", default="approved", help="status written by --approve (default: approved)")
    ap.add_argument("--note", default="")
    ap.add_argument("--json", action="store_true", help="print machine-readable output")
    a = ap.parse_args()
    rulefile.utf8_stdout()

    path, _ = rulefile.resolve(a)
    obj, _ = rulefile.load(path)
    cats = rulefile.categories(obj["MeasurementProfile"])
    base = rulefile.load_json(a.baseline) if a.baseline and os.path.exists(a.baseline) else {}

    if a.approve:
        if not a.baseline:
            raise SystemExit("--approve needs --baseline")
        unknown = [c for c in a.approve if c not in cats]
        if unknown:
            raise SystemExit("not a category of this file: %s" % ", ".join(unknown))
        today = datetime.date.today().isoformat()
        with open(a.baseline + ".log", "a", encoding="utf-8") as log:
            for c in a.approve:
                old = base.get(c, {}).get("hash")
                base[c] = {"hash": cats[c]["hash"], "count": cats[c]["count"], "status": a.status,
                           "date": today, "note": a.note}
                log.write("%s  %s  %s -> %s  %s  %s\n" % (today, c, old or "-", cats[c]["hash"], a.status, a.note))
        with open(a.baseline, "w", encoding="utf-8") as f:
            json.dump(base, f, indent=2, sort_keys=True)
        print("recorded %s in %s" % (", ".join(a.approve), a.baseline))

    rows = []
    for c in sorted(cats):
        b = base.get(c)
        state = ""
        if b:
            same = b["hash"] == cats[c]["hash"]
            state = b.get("status", "") if same else ("DRIFT (was %s at %s)" % (b.get("status", ""), b["hash"]))
        rows.append({"category": c, "count": cats[c]["count"], "hash": cats[c]["hash"],
                     "reads": cats[c]["refs"], "baseline": state})
    order = rulefile.tiers(cats)
    if a.json:
        print(json.dumps({"rule_file": path, "categories": rows, "approval_order": order}, indent=2))
        return
    print(path)
    print("%-18s %5s  %-10s  %-30s %s" % ("category", "rules", "hash", "baseline", "reads"))
    for r in rows:
        print("%-18s %5d  %-10s  %-30s %s" % (r["category"], r["count"], r["hash"], r["baseline"],
                                             ", ".join(r["reads"])))
    print("\napproval order (approve each tier before the next):")
    for i, t in enumerate(order, 1):
        print("  %d. %s" % (i, ", ".join(t)))
    drift = [r["category"] for r in rows if r["baseline"].startswith("DRIFT")]
    if a.baseline:
        print("\n" + ("drift: " + ", ".join(drift) if drift else "no drift against %s" % a.baseline))
    stale = sorted(set(base) - set(cats))
    if stale:
        print("in the baseline but not in the file: " + ", ".join(stale))


if __name__ == "__main__":
    main()
