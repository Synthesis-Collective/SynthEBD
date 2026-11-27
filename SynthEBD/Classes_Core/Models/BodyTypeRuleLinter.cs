using System.Text.RegularExpressions;

namespace SynthEBD;

/// <summary>
/// Static QC checks on one body-type rule file's Auto-Annotation profile (the CLI's <c>lint</c> verb). Reads only
/// the file: nothing is measured. What "reads" means follows the engine:
/// <list type="bullet">
/// <item>A rule reads the measurements its conditions name, but only through <b>active</b> routes (non-draft rules,
/// routes not switched off) -- the patcher never evaluates the others.</item>
/// <item>A measurement that is read also reads its ratio operands (<see cref="MeasurementMath.TryGetRatioOperands"/>),
/// its key vertices and its region; a key vertex with the Region strategy reads its region.</item>
/// </list>
/// Codes and severities are stable so callers can filter them. <see cref="Severity.Error"/> means the file does
/// something it cannot mean (a reference that resolves to nothing, a route that can never match, a condition the
/// engine can never evaluate); <see cref="Severity.Warning"/> means dead or redundant content; <see cref="Severity.Info"/>
/// is context.
/// </summary>
public static class BodyTypeRuleLinter
{
    public enum Severity { Info, Warning, Error }

    public sealed class Finding
    {
        public string Code { get; set; } = "";
        public Severity Severity { get; set; }
        /// <summary>What the finding is about, e.g. <c>measurement "Waist Width"</c> or
        /// <c>rule Waist=Wide, route 2</c>.</summary>
        public string Subject { get; set; } = "";
        public string Message { get; set; } = "";
    }

    public static class Codes
    {
        public const string DuplicateName = "DuplicateName";
        public const string DanglingKeyVertex = "DanglingKeyVertex";
        public const string DanglingRegion = "DanglingRegion";
        public const string DanglingMeasurement = "DanglingMeasurement";
        public const string DanglingDescriptor = "DanglingDescriptor";
        public const string DescriptorOnlyManual = "DescriptorOnlyFromManual";
        public const string UnknownSlider = "UnknownSlider";
        public const string ConditionOnDisabledMeasurement = "ConditionOnDisabledMeasurement";
        public const string ImpossibleRoute = "ImpossibleRoute";
        public const string EmptyRoute = "EmptyRoute";
        public const string RepeatedCondition = "RepeatedCondition";
        public const string ImpliedCondition = "ImpliedCondition";
        public const string RepeatedRoute = "RepeatedRoute";
        public const string UnreadEnabledMeasurement = "UnreadEnabledMeasurement";
        public const string UnreadMeasurement = "UnreadMeasurement";
        public const string UnreadKeyVertex = "UnreadKeyVertex";
        public const string UnreadRegion = "UnreadRegion";
        public const string SideContradiction = "SideContradiction";
        public const string SideUnchecked = "SideUnchecked";
    }

    /// <summary>Optional context the file alone doesn't carry.</summary>
    public sealed class Context
    {
        /// <summary>Every (Category, Value) the user's descriptor catalog defines. Null = check against the file's
        /// own rule outputs, defaults and <see cref="BodyTypeRuleSet.DescriptorDefinitions"/> only.</summary>
        public ISet<(string Category, string Value)>? CatalogDescriptors { get; set; }
        /// <summary>Slider names known for the body type (catalog plus installed presets), case-insensitive.
        /// Null = slider names are not checked.</summary>
        public ISet<string>? KnownSliders { get; set; }
    }

    /// <summary>Half-width (game units) of the band around X = 0 treated as the midline: a position inside it is
    /// neither side.</summary>
    public const float MidlineTolerance = 0.25f;

    public static List<Finding> Lint(BodyTypeRuleSet ruleSet, Context? context = null)
    {
        var findings = new List<Finding>();
        var profile = ruleSet?.MeasurementProfile;
        if (profile == null) return findings;
        context ??= new Context();

        var keyVertices = FirstByName(profile.KeyVertices, k => k?.Name, "key vertex", findings);
        var regions = FirstByName(profile.Regions, r => r?.Name, "region", findings);
        var measurements = FirstByName(profile.Measurements, m => m?.Name, "measurement", findings);
        var cached = MeasurementMath.CachedMeasurementNames(profile.Measurements);

        CheckReferences(profile, keyVertices, regions, measurements, findings);
        CheckRules(ruleSet!, profile, measurements, cached, context, findings);
        CheckUsage(profile, keyVertices, regions, measurements, findings);
        CheckSides(keyVertices, regions, measurements, findings);
        return findings;
    }

    // ── names and references ────────────────────────────────────────────────────────────────

    private static Dictionary<string, T> FirstByName<T>(IEnumerable<T?>? items, Func<T?, string?> name, string kind, List<Finding> findings)
        where T : class
    {
        var byName = new Dictionary<string, T>(StringComparer.Ordinal);
        foreach (var item in items ?? Enumerable.Empty<T?>())
        {
            var n = name(item);
            if (item == null || string.IsNullOrEmpty(n)) continue;
            if (!byName.TryAdd(n, item))
            {
                Add(findings, Codes.DuplicateName, Severity.Error, kind + " \"" + n + "\"",
                    "Defined more than once; only the first definition is used.");
            }
        }
        return byName;
    }

    private static void CheckReferences(BodyTypeProfile profile, Dictionary<string, NamedKeyVertex> keyVertices,
        Dictionary<string, NamedRegion> regions, Dictionary<string, MeasurementDefinition> measurements, List<Finding> findings)
    {
        foreach (var kv in keyVertices.Values)
        {
            if (kv.Strategy == KeyVertexStrategy.Region && !string.IsNullOrEmpty(kv.RegionRefName) && !regions.ContainsKey(kv.RegionRefName))
            {
                Add(findings, Codes.DanglingRegion, Severity.Error, "key vertex \"" + kv.Name + "\"",
                    "Reads region \"" + kv.RegionRefName + "\", which is not defined.");
            }
        }
        foreach (var m in measurements.Values)
        {
            string subject = "measurement \"" + m.Name + "\"";
            foreach (var v in VertexRefs(m))
            {
                if (!keyVertices.ContainsKey(v))
                    Add(findings, Codes.DanglingKeyVertex, Severity.Error, subject, "Reads key vertex \"" + v + "\", which is not defined.");
            }
            if (MeasurementMath.ReadsRegion(m.Kind) && !string.IsNullOrEmpty(m.RegionRefName) && !regions.ContainsKey(m.RegionRefName))
            {
                Add(findings, Codes.DanglingRegion, Severity.Error, subject, "Reads region \"" + m.RegionRefName + "\", which is not defined.");
            }
            if (m.Kind == MeasurementKind.MeasurementRatio)
            {
                foreach (var operand in RatioOperands(m))
                {
                    if (!measurements.ContainsKey(operand))
                        Add(findings, Codes.DanglingMeasurement, Severity.Error, subject, "Ratio reads measurement \"" + operand + "\", which is not defined.");
                }
            }
        }
    }

    /// <summary>The key-vertex names a measurement reads: the first <see cref="MeasurementMath.VertexRefCount"/>
    /// entries (RegionVolume and Girth read none; ratios read none).</summary>
    private static IEnumerable<string> VertexRefs(MeasurementDefinition m)
    {
        if (m.Kind is MeasurementKind.RegionVolume or MeasurementKind.Girth or MeasurementKind.MeasurementRatio) yield break;
        int count = MeasurementMath.VertexRefCount(m.Kind);
        foreach (var v in (m.VertexRefNames ?? new()).Take(count))
        {
            if (!string.IsNullOrWhiteSpace(v)) yield return v;
        }
    }

    private static IEnumerable<string> RatioOperands(MeasurementDefinition m)
    {
        if (MeasurementMath.TryGetRatioOperands(m, out var num, out var den))
        {
            yield return num;
            yield return den;
        }
    }

    // ── rules ───────────────────────────────────────────────────────────────────────────────

    private static string RuleSubject(MeasurementRule rule) =>
        "rule " + (rule.Descriptor?.Category ?? "?") + "=" + (rule.Descriptor?.Value ?? "?") + (rule.IsDraft ? " (draft)" : "");

    private static void CheckRules(BodyTypeRuleSet ruleSet, BodyTypeProfile profile, Dictionary<string, MeasurementDefinition> measurements,
        HashSet<string> cached, Context context, List<Finding> findings)
    {
        var rules = (profile.Rules ?? new()).Where(r => r?.Descriptor != null && !string.IsNullOrEmpty(r.Descriptor.Category)).ToList();

        // What a DescriptorRef can see: rule outputs and category defaults (automatic), else only a Manual annotation.
        var produced = new HashSet<(string, string)>(rules.Select(r => (r.Descriptor.Category, r.Descriptor.Value ?? "")));
        foreach (var (category, value) in profile.DefaultDescriptorValuesByCategory ?? new())
        {
            if (!string.IsNullOrEmpty(category) && !string.IsNullOrEmpty(value)) produced.Add((category, value));
        }
        var defined = new HashSet<(string, string)>(context.CatalogDescriptors ?? new HashSet<(string, string)>());
        foreach (var shell in ruleSet.DescriptorDefinitions ?? new())
        {
            foreach (var d in shell?.Descriptors ?? new())
            {
                if (shell?.Category != null && d?.ID?.Value != null) defined.Add((shell.Category, d.ID.Value));
            }
        }

        var reportedRepeats = new HashSet<string>(StringComparer.Ordinal);
        var routeKeysByRule = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var rule in rules)
        {
            string ruleSubject = RuleSubject(rule);
            var groups = rule.GroupsORlogic ?? new();
            var seenRoutes = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int g = 0; g < groups.Count; g++)
            {
                var group = groups[g];
                if (group == null) continue;
                string subject = ruleSubject + ", route " + (g + 1) + (group.IsDisabled ? " (switched off)" : "");
                var conditions = (group.ConditionsANDlogic ?? new()).Where(c => c != null).ToList();
                if (conditions.Count == 0)
                {
                    // The engine skips an empty route: it never matches.
                    Add(findings, Codes.EmptyRoute, Severity.Warning, subject, "Route has no conditions, so it never matches.");
                    continue;
                }

                foreach (var c in conditions) CheckCondition(c, subject, measurements, cached, produced, defined, context, findings);

                if (Contradiction(conditions) is { } why)
                {
                    Add(findings, Codes.ImpossibleRoute, Severity.Error, subject, "Can never match: " + why + ".");
                }
                foreach (var (code, message) in Redundancies(conditions))
                {
                    Add(findings, code, Severity.Warning, subject, message);
                }

                string routeKey = RouteKey(conditions);
                if (seenRoutes.TryGetValue(routeKey, out int first))
                {
                    Add(findings, Codes.RepeatedRoute, Severity.Warning, subject, "Same conditions as route " + first + ".");
                }
                else
                {
                    seenRoutes[routeKey] = g + 1;
                }
            }

            // The same descriptor produced by two rules with an identical route is a repeat too.
            string ruleKey = rule.Descriptor.Category + "=" + rule.Descriptor.Value + "|" + rule.Gender + "|" + rule.IsDraft;
            if (!routeKeysByRule.TryGetValue(ruleKey, out var known))
            {
                known = new HashSet<string>(StringComparer.Ordinal);
                routeKeysByRule[ruleKey] = known;
            }
            foreach (var key in seenRoutes.Keys)
            {
                if (!known.Add(key) && reportedRepeats.Add(ruleKey + "#" + key))
                {
                    Add(findings, Codes.RepeatedRoute, Severity.Warning, ruleSubject,
                        "Another rule for the same descriptor already has route " + seenRoutes[key] + "'s conditions.");
                }
            }
        }
    }

    private static void CheckCondition(MeasurementCondition c, string subject, Dictionary<string, MeasurementDefinition> measurements,
        HashSet<string> cached, HashSet<(string, string)> produced, HashSet<(string, string)> defined, Context context, List<Finding> findings)
    {
        switch (c.Kind)
        {
            case MeasurementConditionKind.Measurement:
                if (string.IsNullOrEmpty(c.MeasurementName) || !measurements.ContainsKey(c.MeasurementName))
                {
                    Add(findings, Codes.DanglingMeasurement, Severity.Error, subject,
                        "Condition reads measurement \"" + c.MeasurementName + "\", which is not defined.");
                }
                else if (!cached.Contains(c.MeasurementName))
                {
                    Add(findings, Codes.ConditionOnDisabledMeasurement, Severity.Error, subject,
                        "Condition reads disabled measurement \"" + c.MeasurementName
                        + "\"; it is never cached, so this rule's category can never be evaluated.");
                }
                break;
            case MeasurementConditionKind.DescriptorRef:
                if (string.IsNullOrEmpty(c.RefCategory)) break;
                var pair = (c.RefCategory, c.RefValue ?? "");
                if (string.IsNullOrEmpty(c.RefValue))
                {
                    if (!produced.Any(p => p.Item1 == c.RefCategory) && !defined.Any(p => p.Item1 == c.RefCategory))
                        Add(findings, Codes.DanglingDescriptor, Severity.Error, subject, "References category \"" + c.RefCategory + "\", which nothing defines.");
                }
                else if (!produced.Contains(pair))
                {
                    if (defined.Contains(pair))
                        Add(findings, Codes.DescriptorOnlyManual, Severity.Info, subject,
                            "References " + c.RefCategory + "=" + c.RefValue + ", which no rule or default produces; only a manual annotation can satisfy it.");
                    else
                        Add(findings, Codes.DanglingDescriptor, Severity.Error, subject,
                            "References " + c.RefCategory + "=" + c.RefValue + ", which no rule, default or descriptor definition provides.");
                }
                break;
            case MeasurementConditionKind.Slider:
                if (context.KnownSliders != null && !string.IsNullOrEmpty(c.SliderName) && !context.KnownSliders.Contains(c.SliderName))
                {
                    Add(findings, Codes.UnknownSlider, Severity.Error, subject,
                        "Reads slider \"" + c.SliderName + "\", which no slider catalog or installed preset of this body type has.");
                }
                break;
        }
    }

    // ── bounds: contradiction and redundancy ────────────────────────────────────────────────

    /// <summary>A one-sided numeric bound: a non-negated &lt;, &lt;=, &gt; or &gt;= condition on a measurement or a
    /// slider (sliders keyed with their Small/Big/Interpolated reading, since each reads a different value).</summary>
    private readonly record struct Bound(string Target, bool Lower, float Value, bool Inclusive, MeasurementCondition Source);

    private static Bound? AsBound(MeasurementCondition c)
    {
        if (c.Negate) return null;
        string? target = c.Kind switch
        {
            MeasurementConditionKind.Measurement when !string.IsNullOrEmpty(c.MeasurementName) => "measurement \"" + c.MeasurementName + "\"",
            MeasurementConditionKind.Slider when !string.IsNullOrEmpty(c.SliderName) => "slider \"" + c.SliderName.ToLowerInvariant() + "\" (" + c.SliderType + ")",
            _ => null,
        };
        if (target == null) return null;
        return c.Comparator switch
        {
            MeasurementComparator.GreaterThan => new Bound(target, true, c.Value, false, c),
            MeasurementComparator.GreaterThanOrEqual => new Bound(target, true, c.Value, true, c),
            MeasurementComparator.LessThan => new Bound(target, false, c.Value, false, c),
            MeasurementComparator.LessThanOrEqual => new Bound(target, false, c.Value, true, c),
            _ => null,
        };
    }

    /// <summary>Why a route's bounds can't all hold at once, or null. Only lower-vs-upper bounds on one target are
    /// judged; equality tests and negations are left alone.</summary>
    internal static string? Contradiction(IReadOnlyList<MeasurementCondition> conditions)
    {
        var bounds = conditions.Select(AsBound).OfType<Bound>().ToList();
        foreach (var target in bounds.Select(b => b.Target).Distinct())
        {
            var lows = bounds.Where(b => b.Target == target && b.Lower).ToList();
            var highs = bounds.Where(b => b.Target == target && !b.Lower).ToList();
            if (lows.Count == 0 || highs.Count == 0) continue;
            var lo = lows.OrderByDescending(b => b.Value).ThenBy(b => b.Inclusive).First();
            var hi = highs.OrderBy(b => b.Value).ThenBy(b => b.Inclusive).First();
            if (lo.Value > hi.Value || (lo.Value == hi.Value && !(lo.Inclusive && hi.Inclusive)))
            {
                return target + " " + Describe(lo) + " and " + Describe(hi);
            }
        }
        return null;
    }

    private static string Describe(Bound b) => (b.Lower ? (b.Inclusive ? ">= " : "> ") : (b.Inclusive ? "<= " : "< "))
        + b.Value.ToString("R", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>True if bound <paramref name="a"/> implies bound <paramref name="b"/> (same target and direction).</summary>
    private static bool Implies(Bound a, Bound b)
    {
        if (a.Lower) return a.Value > b.Value || (a.Value == b.Value && (!a.Inclusive || b.Inclusive));
        return a.Value < b.Value || (a.Value == b.Value && (!a.Inclusive || b.Inclusive));
    }

    /// <summary>Exact repeats, and looser bounds implied by a tighter one on the same target and direction. Of two
    /// equal bounds only the later is reported (it is a repeat, and repeats are reported once).</summary>
    internal static IEnumerable<(string Code, string Message)> Redundancies(IReadOnlyList<MeasurementCondition> conditions)
    {
        var keys = conditions.Select(ConditionKey).ToList();
        var repeated = new HashSet<int>();
        for (int i = 0; i < conditions.Count; i++)
        {
            int earlier = keys.IndexOf(keys[i]);
            if (earlier < i)
            {
                repeated.Add(i);
                yield return (Codes.RepeatedCondition, "Condition " + (i + 1) + " repeats condition " + (earlier + 1) + ".");
            }
        }
        var bounds = conditions.Select((c, i) => (Bound: AsBound(c), Index: i)).Where(x => x.Bound != null && !repeated.Contains(x.Index)).ToList();
        foreach (var (bound, i) in bounds)
        {
            var b = bound!.Value;
            var implier = bounds.FirstOrDefault(o => o.Index != i && o.Bound!.Value.Target == b.Target && o.Bound.Value.Lower == b.Lower
                && Implies(o.Bound.Value, b) && !Implies(b, o.Bound.Value));
            if (implier.Bound != null)
            {
                yield return (Codes.ImpliedCondition, "Condition " + (i + 1) + " (" + b.Target + " " + Describe(b) + ") is implied by condition "
                    + (implier.Index + 1) + " (" + Describe(implier.Bound.Value) + ").");
            }
        }
    }

    private static string ConditionKey(MeasurementCondition c) => c.Kind switch
    {
        MeasurementConditionKind.Measurement => "M|" + c.MeasurementName + "|" + c.Comparator + "|" + c.Value.ToString("R", System.Globalization.CultureInfo.InvariantCulture) + "|" + c.Negate,
        MeasurementConditionKind.Slider => "S|" + (c.SliderName ?? "").ToLowerInvariant() + "|" + c.SliderType + "|" + c.Comparator + "|" + c.Value.ToString("R", System.Globalization.CultureInfo.InvariantCulture) + "|" + c.Negate,
        _ => "D|" + c.RefCategory + "|" + c.RefValue + "|" + c.Negate,
    };

    private static string RouteKey(IEnumerable<MeasurementCondition> conditions) =>
        string.Join("&", conditions.Select(ConditionKey).Distinct().OrderBy(k => k, StringComparer.Ordinal));

    // ── usage ───────────────────────────────────────────────────────────────────────────────

    private static void CheckUsage(BodyTypeProfile profile, Dictionary<string, NamedKeyVertex> keyVertices,
        Dictionary<string, NamedRegion> regions, Dictionary<string, MeasurementDefinition> measurements, List<Finding> findings)
    {
        var active = ReadSet(profile, keyVertices, measurements, activeOnly: true);
        var any = ReadSet(profile, keyVertices, measurements, activeOnly: false);

        string Only(string kind, string name, HashSet<string> anyReads) => anyReads.Contains(kind + ":" + name)
            ? " Only draft rules or switched-off routes read it."
            : "";

        foreach (var m in measurements.Values)
        {
            if (active.Contains("M:" + m.Name)) continue;
            if (m.Enabled)
                Add(findings, Codes.UnreadEnabledMeasurement, Severity.Warning, "measurement \"" + m.Name + "\"",
                    "Enabled, so every scan computes and caches it, but no rule reads it, directly or through a ratio." + Only("M", m.Name, any));
            else
                Add(findings, Codes.UnreadMeasurement, Severity.Warning, "measurement \"" + m.Name + "\"",
                    "No rule reads it, directly or through a ratio." + Only("M", m.Name, any));
        }
        foreach (var kv in keyVertices.Values)
        {
            if (!active.Contains("K:" + kv.Name))
                Add(findings, Codes.UnreadKeyVertex, Severity.Warning, "key vertex \"" + kv.Name + "\"",
                    "No measurement a rule reads uses it." + Only("K", kv.Name, any));
        }
        foreach (var r in regions.Values)
        {
            if (!active.Contains("R:" + r.Name))
                Add(findings, Codes.UnreadRegion, Severity.Warning, "region \"" + r.Name + "\"",
                    "No measurement or key vertex a rule reads uses it." + Only("R", r.Name, any));
        }
    }

    /// <summary>Everything rules read, as "M:name", "K:name", "R:name". <paramref name="activeOnly"/> counts only
    /// non-draft rules and routes that are switched on.</summary>
    private static HashSet<string> ReadSet(BodyTypeProfile profile, Dictionary<string, NamedKeyVertex> keyVertices,
        Dictionary<string, MeasurementDefinition> measurements, bool activeOnly)
    {
        var read = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>();
        foreach (var rule in profile.Rules ?? new())
        {
            if (rule == null || (activeOnly && rule.IsDraft)) continue;
            foreach (var group in rule.GroupsORlogic ?? new())
            {
                if (group == null || (activeOnly && group.IsDisabled)) continue;
                foreach (var c in group.ConditionsANDlogic ?? new())
                {
                    if (c?.Kind == MeasurementConditionKind.Measurement && !string.IsNullOrEmpty(c.MeasurementName)
                        && read.Add("M:" + c.MeasurementName))
                    {
                        queue.Enqueue(c.MeasurementName);
                    }
                }
            }
        }
        while (queue.Count > 0)
        {
            if (!measurements.TryGetValue(queue.Dequeue(), out var m)) continue;
            foreach (var operand in m.Kind == MeasurementKind.MeasurementRatio ? RatioOperands(m) : Enumerable.Empty<string>())
            {
                if (read.Add("M:" + operand)) queue.Enqueue(operand);
            }
            foreach (var v in VertexRefs(m))
            {
                if (read.Add("K:" + v) && keyVertices.TryGetValue(v, out var kv)
                    && kv.Strategy == KeyVertexStrategy.Region && !string.IsNullOrEmpty(kv.RegionRefName))
                {
                    read.Add("R:" + kv.RegionRefName);
                }
            }
            if (MeasurementMath.ReadsRegion(m.Kind) && !string.IsNullOrEmpty(m.RegionRefName)) read.Add("R:" + m.RegionRefName);
        }
        return read;
    }

    // ── sides ───────────────────────────────────────────────────────────────────────────────

    /// <summary>Splits a name into words at non-letters and lower-to-upper case changes ("L_HipOuter" -> L, Hip, Outer).</summary>
    private static readonly Regex WordSplit = new(@"[^A-Za-z]+|(?<=[a-z])(?=[A-Z])", RegexOptions.Compiled);

    /// <summary>-1 when <paramref name="name"/> says Left, +1 when it says Right (the NPC's own side: +X is the NPC's
    /// right), 0 when it says neither or both. Matches the words Left/Right in any case and a lone capital L/R
    /// word (L_Hip, Hip R).</summary>
    internal static int NamedSide(string name)
    {
        var words = WordSplit.Split(name ?? "").Where(w => w.Length > 0).ToList();
        bool left = words.Any(w => w == "L" || w.Equals("left", StringComparison.OrdinalIgnoreCase));
        bool right = words.Any(w => w == "R" || w.Equals("right", StringComparison.OrdinalIgnoreCase));
        return left == right ? 0 : left ? -1 : 1;
    }

    /// <summary>The side a stored position lies on: -1 for -X (NPC's left), +1 for +X (NPC's right), 0 on the
    /// midline or when a box straddles it; null when the file stores no position (Explicit and Region key
    /// vertices are resolved against the mesh).</summary>
    internal static int? StoredSide(NamedKeyVertex kv) => kv.Strategy switch
    {
        KeyVertexStrategy.BoundingBox => SideOfSpan(kv.BoxMinX, kv.BoxMaxX),
        KeyVertexStrategy.Coordinate => SideOfSpan(kv.CoordX, kv.CoordX),
        _ => null,
    };

    internal static int SideOfSpan(float minX, float maxX)
    {
        if (minX > maxX) (minX, maxX) = (maxX, minX);
        if (minX > MidlineTolerance) return 1;
        if (maxX < -MidlineTolerance) return -1;
        return 0;
    }

    private static string SideWord(int side) => side < 0 ? "left (-X)" : "right (+X)";

    private static void CheckSides(Dictionary<string, NamedKeyVertex> keyVertices, Dictionary<string, NamedRegion> regions,
        Dictionary<string, MeasurementDefinition> measurements, List<Finding> findings)
    {
        var unchecked_ = new List<string>();
        var kvSides = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var kv in keyVertices.Values)
        {
            int? stored = StoredSide(kv);
            if (stored.HasValue) kvSides[kv.Name] = stored.Value;
            int named = NamedSide(kv.Name);
            if (named == 0) continue;
            if (!stored.HasValue) { unchecked_.Add(kv.Name); continue; }
            if (stored.Value != 0 && stored.Value != named)
            {
                Add(findings, Codes.SideContradiction, Severity.Warning, "key vertex \"" + kv.Name + "\"",
                    "Named " + SideWord(named) + " but its " + kv.Strategy + " position is on the NPC's " + SideWord(stored.Value)
                    + " (+X is the NPC's right; the model faces -Z).");
            }
        }
        foreach (var r in regions.Values)
        {
            int named = NamedSide(r.Name);
            int stored = SideOfSpan(r.BoxMinX, r.BoxMaxX);
            if (named != 0 && stored != 0 && stored != named)
            {
                Add(findings, Codes.SideContradiction, Severity.Warning, "region \"" + r.Name + "\"",
                    "Named " + SideWord(named) + " but its box lies on the NPC's " + SideWord(stored) + " (+X is the NPC's right; the model faces -Z).");
            }
        }
        foreach (var m in measurements.Values)
        {
            int named = NamedSide(m.Name);
            if (named == 0) continue;
            var sides = VertexRefs(m).Select(v => kvSides.TryGetValue(v, out var s) ? s : (int?)null).ToList();
            if (sides.Count == 0 || sides.Any(s => s == null)) continue;
            var nonMid = sides.Where(s => s != 0).Distinct().ToList();
            if (nonMid.Count == 1 && nonMid[0] != named)
            {
                Add(findings, Codes.SideContradiction, Severity.Warning, "measurement \"" + m.Name + "\"",
                    "Named " + SideWord(named) + " but every key vertex it reads lies on the NPC's " + SideWord(nonMid[0]!.Value) + ".");
            }
        }
        if (unchecked_.Count > 0)
        {
            Add(findings, Codes.SideUnchecked, Severity.Info, "key vertices",
                "Side not checked (position comes from the mesh, not the file): " + string.Join(", ", unchecked_.OrderBy(n => n, StringComparer.Ordinal)) + ".");
        }
    }

    private static void Add(List<Finding> findings, string code, Severity severity, string subject, string message) =>
        findings.Add(new Finding { Code = code, Severity = severity, Subject = subject, Message = message });
}
