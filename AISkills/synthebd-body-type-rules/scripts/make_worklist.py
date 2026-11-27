"""Write a worklist for the Annotation queue (Sampling = List) plus its answer key.

  python make_worklist.py --cache "<profile>.measurement_cache.json" --labels evaluate.json --category Waist ^
      --out waist_review.txt --exclude waist_verdicts.json old_list.txt ^
      --random 6 --near "Waist to Butt Width" 0.69 0.03 10 --controls 4 --show "Waist to Butt Width" "Waist to Hip"

Blocks, written in this order (each optional):
  --per-label N        blind: N random slices per current label of --category (needs --labels)
  --random N           blind: N random slices
  --near M CUT BAND N  N slices with measurement M within BAND of CUT, spread evenly over both sides
  --ladder M N         N slices walking measurement M from its lowest to its highest value
  --controls N         random slices further than 3 x BAND from every --near cut (bodies that should not move)
Blind blocks get no notes; the others show the --show measurements (and the --near / --ladder one). Calls are
never written to the list; they are in the key (<out>_key.json), with every label and the shown values.

Every slice is fresh: one slice per preset name family, no family already in --exclude (verdict exports, old
worklists or key files), and no slice whose shown measurements equal an excluded or already picked one (an alias).
Optional --avoid: a file of words or phrases (one per line, # comments); presets whose names contain one are left
out. Use it only when the user asks for certain presets to stay off their lists.
"""
import argparse
import json
import os
import random

import rulefile


def excluded_families(paths):
    fams = set()
    for p in paths or []:
        if p.lower().endswith(".txt"):
            fams |= {rulefile.family(pr) for pr, _ in rulefile.read_worklist(p)}
            continue
        d = rulefile.load_json(p)
        rows = d.get("Rows") or d.get("rows") or []
        for r in rows:
            name = r.get("Preset") or r.get("preset")
            if name:
                fams.add(rulefile.family(name))
            fams |= {rulefile.family(x) for x in r.get("Aliases") or []}
    return fams


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--cache", required=True)
    ap.add_argument("--labels", help="saved `SynthEBD.CLI evaluate --json` output for the live rules")
    ap.add_argument("--category", required=True, help="the category the user judges this list as")
    ap.add_argument("--out", required=True)
    ap.add_argument("--title", default="", help="header question for the user")
    ap.add_argument("--gender", default="Female")
    ap.add_argument("--weights", type=int, nargs="+", default=[0, 25, 50, 75, 100])
    ap.add_argument("--seed", type=int, default=None)
    ap.add_argument("--avoid", help="optional file of words/phrases (one per line); presets whose names contain one "
                                    "are left out")
    ap.add_argument("--exclude", nargs="+", default=[])
    ap.add_argument("--show", nargs="+", default=[], help="measurements shown in the notes")
    ap.add_argument("--per-label", type=int, default=0)
    ap.add_argument("--random", type=int, default=0)
    ap.add_argument("--near", nargs=4, action="append", metavar=("MEASUREMENT", "CUT", "BAND", "N"), default=[])
    ap.add_argument("--ladder", nargs=2, action="append", metavar=("MEASUREMENT", "N"), default=[])
    ap.add_argument("--controls", type=int, default=0)
    a = ap.parse_args()
    rulefile.utf8_stdout()

    seed = a.seed if a.seed is not None else random.SystemRandom().randrange(10000, 99999)
    rng = random.Random(seed)
    cache = rulefile.load_cache(a.cache)
    labels = rulefile.load_labels(a.labels) if a.labels else {}
    if a.per_label and not labels:
        raise SystemExit("--per-label needs --labels")
    avoid = []
    if a.avoid:
        if not os.path.exists(a.avoid):
            raise SystemExit("no avoid file %s" % a.avoid)
        avoid = [w.strip().lower() for w in open(a.avoid, encoding="utf-8-sig") if w.strip() and not w.startswith("#")]
    near = [(m, float(c), float(b), int(n)) for m, c, b, n in a.near]
    ladders = [(m, int(n)) for m, n in a.ladder]
    needed = set(a.show) | {m for m, *_ in near} | {m for m, _ in ladders}
    names = {m for v in cache.values() for m in v}
    missing = sorted(needed - names)
    if missing:
        raise SystemExit("not in the cache (misspelt, disabled or not yet measured): " + ", ".join(missing))

    pool = [k for k, v in cache.items() if (not a.gender or k[1] in ("", a.gender)) and k[2] in a.weights
            and all(m in v for m in needed)
            and not any(w in k[0].lower() for w in avoid)]
    used_fams = excluded_families(a.exclude)
    excl_keys = {(pr, w) for f in a.exclude if f.lower().endswith(".txt") for pr, w in rulefile.read_worklist(f)}
    sig = lambda k: (k[2],) + tuple(round(cache[k][m], 4) for m in sorted(needed)) if needed else None
    used_sigs = {sig(k) for k in cache if (k[0], k[2]) in excl_keys} if needed else set()
    pool = [k for k in pool if rulefile.family(k[0]) not in used_fams]
    rng.shuffle(pool)

    picked = []

    def take(cands, n):
        out = []
        for k in cands:
            if len(out) >= n:
                break
            f = rulefile.family(k[0])
            if f in used_fams or (needed and sig(k) in used_sigs):
                continue
            used_fams.add(f)
            if needed:
                used_sigs.add(sig(k))
            out.append(k)
        return out

    def spread(cands, n, key):
        """n slices evenly spaced along key over cands (sorted), skipping used families."""
        cands = sorted(cands, key=key)
        if len(cands) <= n:
            return take(cands, n)
        out = []
        for i in range(n):
            j = round(i * (len(cands) - 1) / max(1, n - 1))
            got = take(cands[j:] + cands[:j], 1)
            out += got
        return out

    cat_label = lambda k: ", ".join((rulefile.lookup(labels, *k) or {}).get(a.category) or ["(none)"]) if labels else ""
    if a.per_label:
        by = {}
        for k in pool:
            by.setdefault(cat_label(k), []).append(k)
        for lab in sorted(by):
            picked += [(k, "per-label", True, None) for k in take(by[lab], a.per_label)]
    if a.random:
        picked += [(k, "random", True, None) for k in take(pool, a.random)]
    for m, cut, band, n in near:
        lo = [k for k in pool if cut - band <= cache[k][m] < cut]
        hi = [k for k in pool if cut <= cache[k][m] <= cut + band]
        val = lambda k, m=m: cache[k][m]
        picked += [(k, "near %s %g" % (m, cut), False, m) for k in spread(lo, n // 2, val) + spread(hi, n - n // 2, val)]
    for m, n in ladders:
        picked += [(k, "ladder %s" % m, False, m) for k in spread(pool, n, lambda k, m=m: cache[k][m])]
    if a.controls:
        far = [k for k in pool if all(abs(cache[k][m] - cut) > 3 * band for m, cut, band, _ in near)]
        picked += [(k, "control", False, None) for k in take(far, a.controls)]
    if not picked:
        raise SystemExit("nothing picked: give at least one block, or widen the bands")

    fmt = lambda x: ("%.4g" % x) if abs(x) < 1000 else ("%.1f" % x)
    lines = (["# " + a.title] if a.title else []) + [
        "# Judge as %s. Seed %d. Numbers are measurements at that weight; calls are not shown." % (a.category, seed), ""]
    key_rows = []
    for k, block, blind, meas in picked:
        shown = list(dict.fromkeys(a.show + ([meas] if meas else [])))
        note = "" if blind else ", ".join("%s %s" % (m, fmt(cache[k][m])) for m in shown)
        lines.append("%s | %d | %s" % (k[0], k[2], note))
        key_rows.append({"preset": k[0], "gender": k[1], "weight": k[2], "block": block,
                         "call": (rulefile.lookup(labels, *k) or {}).get(a.category) if labels else None,
                         "labels": rulefile.lookup(labels, *k) if labels else None,
                         "values": {m: cache[k][m] for m in sorted(needed)}})
    with open(a.out, "w", encoding="utf-8", newline="\r\n") as f:
        f.write("\n".join(lines) + "\n")
    key_path = os.path.splitext(a.out)[0] + "_key.json"
    with open(key_path, "w", encoding="utf-8") as f:
        json.dump({"category": a.category, "seed": seed, "cache": a.cache, "labels": a.labels, "rows": key_rows},
                  f, indent=1, ensure_ascii=False)
    print("wrote %d slices to %s (key %s), seed %d" % (len(picked), a.out, key_path, seed))
    for k, block, _, _ in picked:
        print("  %s@%d  [%s]" % (k[0], k[2], block))


if __name__ == "__main__":
    main()
