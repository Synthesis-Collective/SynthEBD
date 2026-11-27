"""Score the user's verdicts against the rules' labels, and against a candidate's.

  python score_verdicts.py --category Waist --verdicts waist_verdicts.json waist_review2_verdicts.json ^
      --labels live_eval.json [--candidate cand_eval.json] [--tags] [--list waist_review2.txt] [--json]

--verdicts  Annotation queue / Panel exports, oldest first; a later file overrides an earlier one per slice.
--labels    saved `SynthEBD.CLI evaluate --json` output for the live rules; --candidate the same for a candidate.
--tags      the category is a tag set (several values can apply): scores each value (agree, missed, extra).
            Without it the category is single-choice: a read agrees when the rules give one of the values the
            user marked (two marked values = borderline, either is fine).
--list      with --tags: slices on this worklist that got no verdict count as "no value applies".

Prints agreement, a read -> rules table, and every disagreement as preset@weight. With --candidate, also the
reads the candidate fixes and the ones it breaks. Discuss disagreements with the user before treating reads as
final; collapse alias families before fitting (the export already lists one row per family).
"""
import argparse
import collections
import json

import rulefile


def single_agree(read, rules):
    return bool(rules) and set(rules) <= set(read)


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--category", required=True)
    ap.add_argument("--verdicts", nargs="+", required=True)
    ap.add_argument("--labels", required=True)
    ap.add_argument("--candidate")
    ap.add_argument("--tags", action="store_true")
    ap.add_argument("--list", help="worklist whose unverdicted slices count as 'none' (with --tags)")
    ap.add_argument("--json", action="store_true")
    a = ap.parse_args()
    rulefile.utf8_stdout()

    reads = rulefile.load_verdicts(a.verdicts, a.category)
    if a.list and a.tags:
        for preset, weight in rulefile.read_worklist(a.list):
            if not any(p == preset and w == weight for p, _, w in reads):
                reads[(preset, "", weight)] = ([], [])
    runs = {"rules": rulefile.load_labels(a.labels)}
    if a.candidate:
        runs["candidate"] = rulefile.load_labels(a.candidate)

    rows, missing = [], []
    for (preset, gender, weight), (vals, aliases) in sorted(reads.items()):
        got = {}
        for name, table in runs.items():
            lab = rulefile.lookup(table, preset, gender, weight)
            got[name] = None if lab is None else sorted(lab.get(a.category) or [])
        if got["rules"] is None:
            missing.append("%s@%d" % (preset, weight))
            continue
        rows.append({"slice": "%s@%d" % (preset, weight), "read": sorted(vals), **got, "aliases": aliases})

    def agree(r, name):
        if r[name] is None:
            return None
        return set(r["read"]) == set(r[name]) if a.tags else single_agree(r["read"], r[name])

    out = {"category": a.category, "reads": len(rows), "missing": missing}
    for name in runs:
        out[name + "_agree"] = sum(1 for r in rows if agree(r, name))
    if a.tags:
        per = collections.defaultdict(lambda: collections.Counter())
        for r in rows:
            for v in set(r["read"]) | set(r["rules"]):
                per[v]["agree" if v in r["read"] and v in r["rules"] else "missed" if v in r["read"] else "extra"] += 1
        out["per_value"] = {v: dict(c) for v, c in sorted(per.items())}
    else:
        conf = collections.Counter((" / ".join(r["read"]), ", ".join(r["rules"]) or "(none)") for r in rows)
        out["read_vs_rules"] = [{"read": k[0], "rules": k[1], "count": n} for k, n in sorted(conf.items())]
    out["disagreements"] = [r for r in rows if not agree(r, "rules")]
    if a.candidate:
        out["fixed_by_candidate"] = [r["slice"] for r in rows if not agree(r, "rules") and agree(r, "candidate")]
        out["broken_by_candidate"] = [r["slice"] for r in rows if agree(r, "rules") and agree(r, "candidate") is False]

    if a.json:
        print(json.dumps(out, indent=1, ensure_ascii=False))
        return
    print("%s: %d reads" % (a.category, len(rows)))
    for name in runs:
        print("  %-9s agree on %d of %d" % (name, out[name + "_agree"], len(rows)))
    if missing:
        print("  not in the labels (preset missing or not measured): " + ", ".join(missing))
    if a.tags:
        print("\nper value (agree / missed by the rules / extra from the rules):")
        for v, c in out["per_value"].items():
            print("  %-24s %3d / %3d / %3d" % (v, c.get("agree", 0), c.get("missed", 0), c.get("extra", 0)))
    else:
        print("\nread -> rules:")
        for x in out["read_vs_rules"]:
            print("  %-30s -> %-24s %d" % (x["read"], x["rules"], x["count"]))
    print("\ndisagreements (read | rules%s):" % (" | candidate" if a.candidate else ""))
    for r in out["disagreements"]:
        line = "  %s | %s | %s" % (r["slice"], ", ".join(r["read"]) or "(none)", ", ".join(r["rules"]) or "(none)")
        if a.candidate:
            line += " | " + (", ".join(r["candidate"] or []) or "(none)")
        print(line)
    if a.candidate:
        print("\ncandidate fixes: " + (", ".join(out["fixed_by_candidate"]) or "none"))
        print("candidate breaks: " + (", ".join(out["broken_by_candidate"]) or "none"))


if __name__ == "__main__":
    main()
