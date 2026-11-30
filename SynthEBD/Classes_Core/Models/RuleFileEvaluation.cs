namespace SynthEBD;

/// <summary>
/// Classifies every cached measurement slice of a body type with one rule file, through the same
/// <see cref="AutoAnnotationEngine.DeriveForSlot"/> the patcher and the BodySlides menu use (gender filter,
/// drafts excluded, dependency order, category defaults, Slider conditions, evaluability), and compares two such
/// runs. Headless: the caller supplies the cache entries (<see cref="AutoAnnotationService.ReadCacheEntries"/>)
/// and a preset lookup. Backs the CLI's <c>evaluate</c> verb.
/// </summary>
public static class RuleFileEvaluation
{
    /// <summary>One classified slice. <see cref="Labels"/> holds every category that received a value, values
    /// sorted.</summary>
    public sealed class SliceLabels
    {
        public string PresetLabel { get; set; } = "";
        public Gender Gender { get; set; }
        public int Weight { get; set; }
        public SortedDictionary<string, List<string>> Labels { get; set; } = new(StringComparer.Ordinal);
        /// <summary>Categories with rules or a default that could not be evaluated on this slice (a measurement
        /// they need is not cached), so they got nothing.</summary>
        public List<string> UnevaluableCategories { get; set; } = new();

        public string Key => PresetLabel + "|" + Gender + "|" + Weight;
    }

    /// <summary>A cached slice that was not classified, and why.</summary>
    public sealed class SkippedSlice
    {
        public string PresetLabel { get; set; } = "";
        public Gender Gender { get; set; }
        public int Weight { get; set; }
        public string Reason { get; set; } = "";
    }

    public sealed class Result
    {
        public List<SliceLabels> Slices { get; set; } = new();
        public List<SkippedSlice> Skipped { get; set; } = new();
    }

    public const string ReasonPresetMissing = "preset not installed";
    public const string ReasonSlidersChanged = "preset sliders changed since it was measured";

    /// <summary>
    /// Classifies every entry of <paramref name="cache"/> with <paramref name="profile"/>.
    /// <paramref name="findPreset"/> maps (label, gender) to the installed preset, whose sliders feed Slider
    /// conditions. An entry whose preset is missing, or whose slider hash no longer matches the preset, is skipped
    /// (the same rule <see cref="AutoAnnotationService.DeriveForPreset"/> applies).
    /// <paramref name="respectManual"/> = false (the default) classifies by rules alone: the preset's Manual
    /// annotations neither claim categories nor seed DescriptorRef conditions. True reproduces what the patcher
    /// sees.
    /// </summary>
    public static Result Evaluate(
        BodyTypeProfile profile,
        IReadOnlyDictionary<(string PresetLabel, Gender Gender, int Weight), AutoAnnotationService.SlotMeasurements> cache,
        Func<string, Gender, BodySlideSetting?> findPreset,
        bool respectManual = false)
    {
        var result = new Result();
        if (profile == null || cache == null) return result;

        var rulesOnlyPresets = new Dictionary<BodySlideSetting, BodySlideSetting>(ReferenceEqualityComparer.Instance);
        foreach (var ((label, gender, weight), slot) in cache
                     .OrderBy(kv => kv.Key.PresetLabel, StringComparer.Ordinal)
                     .ThenBy(kv => kv.Key.Gender)
                     .ThenBy(kv => kv.Key.Weight))
        {
            var preset = findPreset(label, gender);
            if (preset == null)
            {
                result.Skipped.Add(new SkippedSlice { PresetLabel = label, Gender = gender, Weight = weight, Reason = ReasonPresetMissing });
                continue;
            }
            if (!string.IsNullOrEmpty(slot?.PresetSliderHash)
                && !string.Equals(slot.PresetSliderHash, MeasurementCacheStore.ComputePresetSliderHash(preset), StringComparison.Ordinal))
            {
                result.Skipped.Add(new SkippedSlice { PresetLabel = label, Gender = gender, Weight = weight, Reason = ReasonSlidersChanged });
                continue;
            }

            var subject = preset;
            if (!respectManual)
            {
                if (!rulesOnlyPresets.TryGetValue(preset, out subject!))
                {
                    subject = RulesOnlyCopy(preset);
                    rulesOnlyPresets[preset] = subject;
                }
            }

            var derived = AutoAnnotationEngine.DeriveForSlot(profile, subject, gender, weight, slot?.Values, slot?.Known);
            var slice = new SliceLabels { PresetLabel = label, Gender = gender, Weight = weight };
            foreach (var d in derived.Descriptors)
            {
                if (!slice.Labels.TryGetValue(d.Category, out var values))
                {
                    values = new List<string>();
                    slice.Labels[d.Category] = values;
                }
                if (!values.Contains(d.Value)) values.Add(d.Value);
            }
            foreach (var values in slice.Labels.Values) values.Sort(StringComparer.Ordinal);
            slice.UnevaluableCategories = derived.UnevaluableCategories.OrderBy(c => c, StringComparer.Ordinal).ToList();
            result.Slices.Add(slice);
        }
        return result;
    }

    /// <summary>A copy of <paramref name="preset"/> carrying only what rules read from it (its sliders), with no
    /// stored annotations or category ownership.</summary>
    private static BodySlideSetting RulesOnlyCopy(BodySlideSetting preset) => new()
    {
        Label = preset.Label,
        SliderGroup = preset.SliderGroup,
        CompatibleBodyTypes = preset.CompatibleBodyTypes,
        SliderValues = preset.SliderValues,
    };

    /// <summary>One label change shared by one or more slices: in <see cref="Category"/>, the old value set became
    /// the new one. A value set is its values joined by "/", or "-" for none.</summary>
    public sealed class LabelChange
    {
        public string Category { get; set; } = "";
        public string Old { get; set; } = "";
        public string New { get; set; } = "";
        public int Count { get; set; }
        public List<string> Slices { get; set; } = new();
    }

    public sealed class Comparison
    {
        /// <summary>Slices classified by both runs.</summary>
        public int ComparedSlices { get; set; }
        /// <summary>Compared slices whose label set differs in at least one category.</summary>
        public int DifferingSlices { get; set; }
        /// <summary>Slices only one run could classify (e.g. a redefined measurement left one side unevaluable is
        /// NOT this -- that shows as a label change; this is a slice skipped outright on one side).</summary>
        public List<string> OnlyInCandidate { get; set; } = new();
        public List<string> OnlyInBaseline { get; set; } = new();
        /// <summary>Changes grouped by category and old -> new, most frequent first.</summary>
        public List<LabelChange> Changes { get; set; } = new();
    }

    /// <summary>Compares <paramref name="candidate"/> with <paramref name="baseline"/> slice by slice.</summary>
    public static Comparison Compare(Result candidate, Result baseline)
    {
        var comparison = new Comparison();
        var baseByKey = baseline.Slices.GroupBy(s => s.Key).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var candByKey = candidate.Slices.GroupBy(s => s.Key).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var changes = new Dictionary<(string, string, string), LabelChange>();

        foreach (var (key, cand) in candByKey.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (!baseByKey.TryGetValue(key, out var old))
            {
                comparison.OnlyInCandidate.Add(key);
                continue;
            }
            comparison.ComparedSlices++;
            bool differs = false;
            foreach (var category in cand.Labels.Keys.Union(old.Labels.Keys).OrderBy(c => c, StringComparer.Ordinal))
            {
                string before = Format(old.Labels, category);
                string after = Format(cand.Labels, category);
                if (before == after) continue;
                differs = true;
                if (!changes.TryGetValue((category, before, after), out var change))
                {
                    change = new LabelChange { Category = category, Old = before, New = after };
                    changes[(category, before, after)] = change;
                }
                change.Count++;
                change.Slices.Add(key);
            }
            if (differs) comparison.DifferingSlices++;
        }
        comparison.OnlyInBaseline = baseByKey.Keys.Where(k => !candByKey.ContainsKey(k)).OrderBy(k => k, StringComparer.Ordinal).ToList();
        comparison.Changes = changes.Values
            .OrderBy(c => c.Category, StringComparer.Ordinal)
            .ThenByDescending(c => c.Count)
            .ThenBy(c => c.Old, StringComparer.Ordinal)
            .ThenBy(c => c.New, StringComparer.Ordinal)
            .ToList();
        return comparison;
    }

    private static string Format(IReadOnlyDictionary<string, List<string>> labels, string category)
        => labels.TryGetValue(category, out var values) && values.Count > 0 ? string.Join("/", values) : "-";
}
