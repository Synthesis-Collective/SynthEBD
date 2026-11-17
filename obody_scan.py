#!/usr/bin/env python3
"""obody_scan.py -- read-only scanner for the OBody Body Type Profile annotation tracker.

Companion to OBODY_ANNOTATION_PROGRESS.md. See that file for the workflow and legend.

For every (profile x descriptor category) it reports -- profiles are read from the active Body Type Rules
file per body type (<root>/Body Type Rules/<name>.json, key "MeasurementProfile"; see load_active_profiles),
or from a pre-D43 OBodySettings.json passed via --settings if it still carries "BodyTypeProfiles":
  * rule count
  * a stable content hash of that category's rules + its default value
    (detects when an APPROVED category has changed since approval = "drift")
  * DescriptorRef cross-category dependencies and a derived suggested approval order
  * (with --detail) the descriptor values covered, measurements used, and ref targets

It reads the baseline hashes recorded in the tracker's machine-state block and flags
drift on cells whose recorded status is "approved" or "provisional". It WRITES NOTHING -- all edits to the
tracker are made by hand. It never invokes PowerShell (pure Python; safe under the repo's
PowerShell deny rule).

Usage:
  python obody_scan.py                 # scan the default portable settings + local tracker
  python obody_scan.py --detail        # also list values/measurements/refs per category
  python obody_scan.py --settings PATH --tracker PATH
"""
import argparse
import collections
import hashlib
import json
import os
import re
import sys
import time

# Default working copy the rules are authored in (the MO2 portable install).
DEFAULT_SETTINGS = (
    r"S:\Dev\MO2\mods\SynthEBD Portable - Patcher Dev"
    r"\SynthEBD\Settings\OBodySettings.json"
)
HERE = os.path.dirname(os.path.abspath(__file__))
DEFAULT_TRACKER = os.path.join(HERE, "OBODY_ANNOTATION_PROGRESS.md")

# Markers that bracket the JSON machine-state island inside the tracker markdown.
STATE_BEGIN = "OBODY-SCAN-STATE:BEGIN"
STATE_END = "OBODY-SCAN-STATE:END"


def load_json(path):
    with open(path, "r", encoding="utf-8-sig") as f:
        return json.load(f)


def load_active_profiles(settings_path, data):
    """Measurement profiles now live in the shareable rule files under <root>/Body Type Rules/
    (one or more per body type), not in OBodySettings.json. Returns the profile of each body type's
    active file, per OBodySettings.SelectedRuleFileByBodyType (fallback: first file by display name)."""
    rules_dir = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(settings_path))), "Body Type Rules")
    if not os.path.isdir(rules_dir):
        return []
    selected = {k.lower(): v.lower() for k, v in (data.get("SelectedRuleFileByBodyType") or {}).items()}
    by_body = {}
    for fn in sorted(os.listdir(rules_dir), key=str.lower):
        if not fn.lower().endswith(".json"):
            continue
        rs = load_json(os.path.join(rules_dir, fn))
        bt = rs.get("BodyTypeName") or ""
        by_body.setdefault(bt.lower(), []).append((rs.get("Name") or fn, fn, rs))
    profiles = []
    for bt, files in by_body.items():
        files.sort(key=lambda x: (x[0].lower(), x[1].lower()))
        pick = next((f for f in files if f[1].lower() == selected.get(bt)), files[0])
        if pick[2].get("MeasurementProfile"):
            profiles.append(pick[2]["MeasurementProfile"])
    return profiles


def canonical(obj):
    """Deterministic JSON string (key order + whitespace normalized)."""
    return json.dumps(obj, sort_keys=True, ensure_ascii=True, separators=(",", ":"))


def normalize_rule(rule):
    """Copy of a rule without its documentation-only Description fields (rule level and per
    AND group), so writing or editing a description never registers as rule drift. A group's
    missing IsDisabled is filled in as false (what the app writes on its next save), so a
    script-appended bare group and its app-saved form hash the same. Likewise a non-Slider
    condition's empty SliderName / default SliderType (written by app saves since the
    Auto-Annotation merge) is dropped."""
    r = {k: v for k, v in rule.items() if k != "Description"}
    if isinstance(r.get("GroupsORlogic"), list):
        groups = []
        for g in r["GroupsORlogic"]:
            if isinstance(g, dict):
                g = {k: v for k, v in g.items() if k != "Description"}
                g.setdefault("IsDisabled", False)
                if isinstance(g.get("ConditionsANDlogic"), list):
                    g["ConditionsANDlogic"] = [
                        {k: v for k, v in c.items() if k not in ("SliderName", "SliderType")}
                        if isinstance(c, dict) and c.get("Kind") != "Slider" and not c.get("SliderName")
                        and c.get("SliderType", "Interpolated") == "Interpolated" else c
                        for c in g["ConditionsANDlogic"]]
            groups.append(g)
        r["GroupsORlogic"] = groups
    return r


def category_hash(rules, default_value):
    """Order-independent hash of a category's rules plus its default descriptor value.

    Rules are canonicalized then sorted, so reordering rules in the file does NOT
    register as drift; any change to a rule's content (or the category default) does.
    """
    parts = sorted(canonical(normalize_rule(r)) for r in rules)
    parts.append("DEFAULT=" + canonical(default_value))
    return hashlib.sha1("\n".join(parts).encode("utf-8")).hexdigest()[:10]


def conditions(rule):
    for group in rule.get("GroupsORlogic") or []:
        for cond in group.get("ConditionsANDlogic") or []:
            yield cond


def scan_profile(profile):
    """Return (cells, edges) for one BodyTypeProfile.

    cells:  category -> {count, hash, values, measurements, refs}
    edges:  source category -> Counter(referenced category -> occurrences), self-loops dropped
    """
    rules_by_cat = collections.defaultdict(list)
    for rule in profile.get("Rules") or []:
        cat = (rule.get("Descriptor") or {}).get("Category") or "(none)"
        rules_by_cat[cat].append(rule)

    defaults = profile.get("DefaultDescriptorValuesByCategory") or {}
    cells = {}
    edges = collections.defaultdict(collections.Counter)

    for cat, rules in rules_by_cat.items():
        values, measurements, refs = set(), set(), set()
        for rule in rules:
            val = (rule.get("Descriptor") or {}).get("Value")
            if val:
                values.add(val)
            for cond in conditions(rule):
                kind = cond.get("Kind")
                if kind == "Measurement" and cond.get("MeasurementName"):
                    measurements.add(cond["MeasurementName"])
                elif kind == "DescriptorRef" and cond.get("RefCategory"):
                    ref_cat = cond["RefCategory"]
                    neg = "!" if cond.get("Negate") else ""
                    refs.add(f"{neg}{ref_cat}:{cond.get('RefValue')}")
                    if ref_cat != cat:  # self-loops don't constrain ordering
                        edges[cat][ref_cat] += 1
        cells[cat] = {
            "count": len(rules),
            "hash": category_hash(rules, defaults.get(cat)),
            "values": sorted(values),
            "measurements": sorted(measurements),
            "refs": sorted(refs),
        }
    return cells, edges


def topo_tiers(categories, edges):
    """Layered topological order: leaves (no cross-category deps) first, aggregators last."""
    remaining = set(categories)
    dep = {c: set(edges.get(c, {})) & remaining for c in remaining}
    tiers = []
    while remaining:
        layer = sorted(c for c in remaining if not (dep[c] & remaining))
        if not layer:  # dependency cycle -- emit the rest as one tier and stop
            tiers.append(sorted(remaining))
            break
        tiers.append(layer)
        remaining -= set(layer)
    return tiers


def extract_state(tracker_path):
    """Pull the recorded {profile: {category: {status, count, hash}}} from the tracker."""
    if not os.path.exists(tracker_path):
        return {}
    text = open(tracker_path, encoding="utf-8-sig").read()
    m = re.search(re.escape(STATE_BEGIN) + r"(.*?)" + re.escape(STATE_END), text, re.S)
    if not m:
        return {}
    jm = re.search(r"\{.*\}", m.group(1), re.S)
    if not jm:
        return {}
    try:
        return json.loads(jm.group(0))
    except json.JSONDecodeError as e:
        print(f"WARN: could not parse machine-state block: {e}", file=sys.stderr)
        return {}


def _fmt_condition(c):
    if c.get("Kind") == "Measurement":
        return f"{c.get('MeasurementName')} {c.get('Comparator')} {c.get('Value')}"
    if c.get("Kind") == "DescriptorRef":
        neg = "NOT " if c.get("Negate") else ""
        return f"{neg}already-labelled {c.get('RefCategory')}:{c.get('RefValue')}"
    if c.get("Kind") == "Slider":
        return f"slider {c.get('SliderName')} ({c.get('SliderType')}) {c.get('Comparator')} {c.get('Value')}"
    return json.dumps(c, sort_keys=True)


def dump_category(profiles, profile_name, category):
    """Print every rule for (profile, category) with its full AND/OR condition tree."""
    prof = next(
        (p for p in profiles if (p.get("BodyTypeName") or "").lower() == profile_name.lower()),
        None,
    )
    if prof is None:
        avail = ", ".join(p.get("BodyTypeName") or "(unnamed)" for p in profiles)
        print(f"Profile not found: {profile_name!r}. Available: {avail}", file=sys.stderr)
        return

    rules = [r for r in prof.get("Rules") or [] if (r.get("Descriptor") or {}).get("Category") == category]
    defaults = prof.get("DefaultDescriptorValuesByCategory") or {}
    mdefs = {m.get("Name"): m for m in prof.get("Measurements") or []}

    print(f"=== {prof.get('BodyTypeName')} / {category}   ({len(rules)} rules) ===")
    print(f"default value: {defaults.get(category, '(none set -- unmatched presets get no ' + category + ' descriptor)')}")
    print("Rules are evaluated per weight slot; first/any match wins per the annotator; a category")
    print("default (if set) fills slots no rule matched. Within a rule: OR of groups, each an AND of conditions.")
    print()

    used_meas = set()
    for r in rules:
        val = (r.get("Descriptor") or {}).get("Value")
        flags = []
        if r.get("IsDraft"):
            flags.append("DRAFT")
        gender = r.get("Gender")
        if gender and gender != "Either":
            flags.append(str(gender))
        flagstr = ("  [" + ", ".join(flags) + "]") if flags else ""
        print(f"[{category} = {val}]{flagstr}   (id {r.get('Id')})")
        groups = r.get("GroupsORlogic") or []
        if not groups:
            print("    (no conditions -- always matches)")
        for gi, g in enumerate(groups, 1):
            if gi > 1:
                print("    -- OR --")
            dis = "  (GROUP DISABLED)" if g.get("IsDisabled") else ""
            print(f"    match if ALL of:{dis}")
            for c in g.get("ConditionsANDlogic") or []:
                print(f"      - {_fmt_condition(c)}")
                if c.get("Kind") == "Measurement" and c.get("MeasurementName"):
                    used_meas.add(c["MeasurementName"])
        print()

    if used_meas:
        print("--- Measurement definitions referenced ---")
        for name in sorted(used_meas):
            m = mdefs.get(name)
            if not m:
                print(f"  {name}: (NOT DEFINED in profile.Measurements)")
                continue
            extras = {k: v for k, v in m.items() if k != "Name" and v not in (None, "", [], {})}
            print(f"  {name}: {json.dumps(extras, sort_keys=True)}")


def main():
    ap = argparse.ArgumentParser(description="Read-only scanner for the OBody annotation tracker.")
    ap.add_argument("--settings", default=DEFAULT_SETTINGS, help="path to OBodySettings.json")
    ap.add_argument("--tracker", default=DEFAULT_TRACKER, help="path to the tracker markdown")
    ap.add_argument("--detail", action="store_true", help="list values/measurements/refs per category")
    ap.add_argument("--category", help="dump the full rule logic for one category, then exit")
    ap.add_argument("--profile", default="CBBE 3BA", help="profile for --category (default: CBBE 3BA)")
    args = ap.parse_args()

    t0 = time.time()
    data = load_json(args.settings)
    dt = time.time() - t0
    profiles = data.get("BodyTypeProfiles") or load_active_profiles(args.settings, data)

    if args.category:
        dump_category(profiles, args.profile, args.category)
        return

    state = extract_state(args.tracker)

    print(f"Settings : {args.settings}")
    print(f"Tracker  : {args.tracker}  ({'machine-state found' if state else 'no machine-state / not found'})")
    print(f"Parsed   : {len(profiles)} profiles in {dt:.1f}s")
    print()

    live = {}
    drift_list = []

    for profile in profiles:
        name = profile.get("BodyTypeName") or "(unnamed)"
        cells, edges = scan_profile(profile)
        live[name] = {"cells": cells, "edges": edges}
        pstate = state.get(name, {})
        total = sum(c["count"] for c in cells.values())
        print(f"=== {name}  (total rules: {total}) ===")
        print(f"  {'Category':<12} {'Cnt':>3}  {'LiveHash':<10}  {'Status':<10} Note")
        for cat in sorted(cells):
            cell = cells[cat]
            cs = pstate.get(cat, {})
            status = cs.get("status", "draft" if cell["count"] else "notstarted")
            note = ""
            if status in ("approved", "provisional"):
                base = cs.get("hash")
                if base and base != cell["hash"]:
                    note = f"*** DRIFT (approved {base})"
                    drift_list.append((name, cat, base, cell["hash"]))
            print(f"  {cat:<12} {cell['count']:>3}  {cell['hash']:<10}  {status:<10} {note}")
            if args.detail:
                print(f"       values : {', '.join(cell['values']) or '-'}")
                print(f"       meas   : {', '.join(cell['measurements']) or '-'}")
                print(f"       refs   : {', '.join(cell['refs']) or '-'}")
        print()

    for name, d in live.items():
        edges = d["edges"]
        print(f"--- {name}: DescriptorRef dependencies (source -> referenced) ---")
        for src in sorted(edges):
            deps = ", ".join(f"{k}({v})" for k, v in sorted(edges[src].items()))
            print(f"  {src:<11} -> {deps}")
        print("  Suggested approval order (leaves first, aggregators last):")
        for i, tier in enumerate(topo_tiers(list(d["cells"].keys()), edges), 1):
            print(f"    tier {i}: {', '.join(tier)}")
        print()

    if drift_list:
        print("!!! DRIFT DETECTED on approved/provisional cells (re-review before trusting) !!!")
        for name, cat, base, now in drift_list:
            print(f"  {name} / {cat}: approved {base} -> now {now}")
    else:
        print("No drift on approved/provisional cells.")
    print()

    # Refreshed machine-state to copy into the tracker. Approved cells keep their baseline
    # hash so drift is not silently cleared; everything else takes the live hash.
    refreshed = {}
    for name, d in live.items():
        pstate = state.get(name, {})
        refreshed[name] = {}
        for cat, cell in sorted(d["cells"].items()):
            cs = pstate.get(cat, {})
            status = cs.get("status", "draft" if cell["count"] else "notstarted")
            hsh = cs.get("hash", cell["hash"]) if status in ("approved", "provisional") else cell["hash"]
            refreshed[name][cat] = {"status": status, "count": cell["count"], "hash": hsh}
    print("Suggested machine-state block (approved baselines preserved):")
    print(json.dumps(refreshed, indent=2, sort_keys=True))


if __name__ == "__main__":
    main()
