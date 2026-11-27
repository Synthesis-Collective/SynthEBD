"""Shared helpers for the body type rule scripts (standard library only).

Finds a SynthEBD instance's rule files the way the app does, reads and writes them in SynthEBD's own JSON
formatting, refuses to write while SynthEBD is running, makes step backups, and hashes each descriptor
category's rules so approvals can be tracked.

"root" is the SynthEBD data folder: the one that holds "Body Type Rules" and "Settings" (in a portable install,
the SynthEBD folder itself).
"""
import collections
import hashlib
import json
import os
import re
import shutil
import subprocess
import sys

RULES_DIR = "Body Type Rules"


# ---------- locating files ----------

def load_json(path):
    with open(path, encoding="utf-8-sig") as f:
        return json.load(f)


def rule_files(root):
    """[(path, parsed rule file)] for every *.json in <root>/Body Type Rules, sorted by file name."""
    d = os.path.join(root, RULES_DIR)
    if not os.path.isdir(d):
        raise SystemExit("no '%s' folder under %s -- pass the SynthEBD data folder as --root" % (RULES_DIR, root))
    return [(os.path.join(d, fn), load_json(os.path.join(d, fn)))
            for fn in sorted(os.listdir(d), key=str.lower) if fn.lower().endswith(".json")]


def active_rule_file(root, body_type):
    """The rule file SynthEBD uses for body_type: the one OBodySettings.SelectedRuleFileByBodyType names, else the
    first file for that body type ordered by (display name, file name)."""
    settings_path = os.path.join(root, "Settings", "OBodySettings.json")
    selected = {}
    if os.path.exists(settings_path):
        sel = load_json(settings_path).get("SelectedRuleFileByBodyType") or {}
        selected = {k.lower(): (v or "").lower() for k, v in sel.items()}
    cands = [((rs.get("Name") or os.path.splitext(os.path.basename(p))[0]).lower(), os.path.basename(p).lower(), p)
             for p, rs in rule_files(root) if (rs.get("BodyTypeName") or "").lower() == body_type.lower()]
    if not cands:
        raise SystemExit("no rule file for body type %r under %s" % (body_type, root))
    cands.sort()
    want = selected.get(body_type.lower())
    return next((c[2] for c in cands if c[1] == want), cands[0][2])


def cache_file(root, rule_file_obj):
    """The measurement cache of a rule file's profile (named after the profile)."""
    name = rule_file_obj["MeasurementProfile"].get("Name") or rule_file_obj.get("BodyTypeName")
    return os.path.join(root, "Settings", "MeasurementCache", name + ".measurement_cache.json")


def resolve(args):
    """(rule file path, root) from --rule-file or --root + --body-type."""
    if getattr(args, "rule_file", None):
        path = os.path.abspath(args.rule_file)
        root = args.root or os.path.dirname(os.path.dirname(path))
        return path, root
    if not (args.root and args.body_type):
        raise SystemExit("pass --rule-file, or --root and --body-type")
    return active_rule_file(args.root, args.body_type), args.root


# ---------- reading and writing ----------

_NUM = re.compile(r'^(\s*(?:"[^"]*": )?-?\d+(?:\.\d+)?)e([+-]?\d+,?)(?=\r?$)', re.M)


def load(path):
    """(parsed object, original text). Keep the text: save() copies its line endings."""
    text = open(path, "rb").read().decode("utf-8-sig")
    return json.loads(text), text


def dumps(obj, like_text=""):
    """JSON in SynthEBD's formatting: 2-space indent, non-ASCII kept, CRLF when the original used it,
    exponents written 1E-05 as Newtonsoft does."""
    nl = "\r\n" if ("\r\n" in like_text or not like_text) else "\n"
    s = json.dumps(obj, indent=2, ensure_ascii=False).replace("\n", nl)
    s = _NUM.sub(lambda m: m.group(1) + "E" + m.group(2), s)
    json.loads(s)
    return s


def save(path, obj, like_text=""):
    with open(path, "wb") as f:
        f.write(dumps(obj, like_text).encode("utf-8"))


def synthebd_running():
    if os.name != "nt":
        return False
    out = subprocess.run(["tasklist", "/FI", "IMAGENAME eq SynthEBD.exe"], capture_output=True, text=True).stdout
    return "SynthEBD.exe" in out


def refuse_if_running():
    if synthebd_running():
        raise SystemExit("REFUSING: SynthEBD.exe is running; it would overwrite the file. Close it and retry.")


def backup(path, tag):
    """Copies path to <path>.pre-<tag>.bak (never overwriting an existing backup); returns the backup path."""
    if not re.fullmatch(r"[A-Za-z0-9_.-]+", tag):
        raise SystemExit("backup tag must be letters, digits, '.', '_' or '-': %r" % tag)
    dst = "%s.pre-%s.bak" % (path, tag)
    if os.path.exists(dst):
        raise SystemExit("backup %s already exists -- choose a new --tag" % dst)
    shutil.copy2(path, dst)
    return dst


# ---------- category hashes ----------

def _canonical(obj):
    return json.dumps(obj, sort_keys=True, ensure_ascii=True, separators=(",", ":"))


def _normalize_rule(rule):
    """A rule without its Description fields, with what an app save adds filled in (a group's IsDisabled =
    false) and what it adds to non-Slider conditions (empty SliderName, default SliderType) dropped, so neither
    a description edit nor a save registers as a change."""
    r = {k: v for k, v in rule.items() if k != "Description"}
    groups = []
    for g in r.get("GroupsORlogic") or []:
        g = {k: v for k, v in g.items() if k != "Description"}
        g.setdefault("IsDisabled", False)
        g["ConditionsANDlogic"] = [
            {k: v for k, v in c.items() if k not in ("SliderName", "SliderType")}
            if c.get("Kind") != "Slider" and not c.get("SliderName")
            and c.get("SliderType", "Interpolated") == "Interpolated" else c
            for c in g.get("ConditionsANDlogic") or []]
        groups.append(g)
    r["GroupsORlogic"] = groups
    return r


def category_hash(rules, default_value):
    """Order-independent 10-hex hash of a category's rules plus its default value."""
    parts = sorted(_canonical(_normalize_rule(r)) for r in rules)
    parts.append("DEFAULT=" + _canonical(default_value))
    return hashlib.sha1("\n".join(parts).encode("utf-8")).hexdigest()[:10]


def categories(profile):
    """{category: {"count", "hash", "refs" (other categories it reads)}} for a MeasurementProfile."""
    by_cat = collections.defaultdict(list)
    for r in profile.get("Rules") or []:
        by_cat[(r.get("Descriptor") or {}).get("Category") or "(none)"].append(r)
    defaults = profile.get("DefaultDescriptorValuesByCategory") or {}
    out = {}
    for cat in set(by_cat) | set(defaults):
        rules = by_cat.get(cat, [])
        refs = {c.get("RefCategory") for r in rules for g in r.get("GroupsORlogic") or []
                for c in g.get("ConditionsANDlogic") or [] if c.get("Kind") == "DescriptorRef"}
        out[cat] = {"count": len(rules), "hash": category_hash(rules, defaults.get(cat)),
                    "refs": sorted(x for x in refs if x and x != cat)}
    return out


def tiers(cats):
    """Approval order: categories that read no other category first, aggregators last."""
    left = set(cats)
    out = []
    while left:
        layer = sorted(c for c in left if not (set(cats[c]["refs"]) & left))
        if not layer:
            out.append(sorted(left))
            break
        out.append(layer)
        left -= set(layer)
    return out


# ---------- slices: the measurement cache, evaluate output, verdicts, worklists ----------

def load_cache(path):
    """{(preset, gender, weight): {measurement: value}} from a measurement cache file (all snapshots)."""
    d = load_json(path)
    out = {}
    for snap in (d.get("MeshSnapshots") or {}).values():
        for e in snap.get("Entries") or []:
            vals = {k: v.get("Value") for k, v in (e.get("Measurements") or {}).items()
                    if isinstance(v, dict) and v.get("Value") is not None}
            out[(e["PresetLabel"], e.get("Gender") or "", int(e["Weight"]))] = vals
    return out


def load_labels(path):
    """{(preset, gender, weight): {category: [values]}} from saved `SynthEBD.CLI evaluate --json` output
    (without --against)."""
    d = load_json(path)
    if "Slices" not in d:
        raise SystemExit("%s is not `evaluate --json` output without --against (no Slices)" % path)
    return {(s["PresetLabel"], s.get("Gender") or "", int(s["Weight"])): s.get("Labels") or {} for s in d["Slices"]}


def load_verdicts(paths, category=None):
    """{(preset, gender, weight): (values, aliases)} from Annotation queue / Panel verdict exports, in order, so a
    later file overrides an earlier one for the same slice. Rows of another category are skipped."""
    out = {}
    for p in paths:
        d = load_json(p)
        if category and d.get("Category") and d["Category"] != category:
            continue
        for r in d.get("Rows") or []:
            vals = r.get("Values") or ([r["Value"]] if r.get("Value") else [])
            out[(r["Preset"], r.get("Gender") or "", int(r["Weight"]))] = (list(vals), list(r.get("Aliases") or []))
    return out


def read_worklist(path):
    """[(preset, weight)] from a worklist file (`preset | weight | note`, `#` comments)."""
    out = []
    for line in open(path, encoding="utf-8-sig"):
        line = line.strip()
        if not line or line.startswith("#"):
            continue
        parts = [x.strip() for x in line.split("|")]
        if len(parts) >= 2 and parts[1].isdigit():
            out.append((parts[0], int(parts[1])))
    return out


def lookup(table, preset, gender, weight):
    """table[(preset, gender, weight)], also matching an entry or a query with no gender."""
    if (preset, gender, weight) in table:
        return table[(preset, gender, weight)]
    for (p, g, w), v in table.items():
        if p == preset and w == weight and (not g or not gender):
            return v
    return None


_VERSION = re.compile(r"^(v?\d+([._]\d+)*[a-z]?|ver|version|final|fixed|new|old|updated?)$")


def family(preset):
    """A preset's name family: lower case, bracketed parts and version or number tokens dropped, so
    'Body v1.1 (Fixed)' and 'Body 2' fall in one family."""
    s = re.sub(r"[\(\[\{][^\)\]\}]*[\)\]\}]", " ", preset.lower())
    toks = [t for t in re.split(r"[^a-z0-9.]+", s) if t and not _VERSION.match(t.strip("."))]
    return " ".join(toks) or preset.lower()


def utf8_stdout():
    try:
        sys.stdout.reconfigure(encoding="utf-8")
    except Exception:
        pass
