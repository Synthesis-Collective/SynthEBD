using System;
using System.Collections.Generic;
using System.Linq;

namespace SynthEBD;

/// <summary>One slice as the annotation Panel orders it: its identity and its value on the Panel's
/// metric (null when the slice has none).</summary>
public readonly record struct PanelSample(string PresetLabel, int Weight, double? Value);

/// <summary>
/// Ordering, sampling and paging for the annotation queue's Panel window
/// (<see cref="VM_AnnotationPanel"/>). Pure and deterministic, like <see cref="SpreadStatistics"/>,
/// so which presets the Panel shows -- and in what order -- is unit-testable without the UI.
/// <para>Every ordering is (value ascending, preset label ordinal, weight), so ties resolve the same
/// way on every open and re-opening the Panel shows the same presets in the same places.</para>
/// </summary>
public static class AnnotationPanelLayout
{
    /// <summary>Default cells per page; the Panel's Per page box overrides it for the window.</summary>
    public const int DefaultPageSize = 100;

    /// <summary>Default N for the Evenly spaced source.</summary>
    public const int DefaultEvenlySpacedCount = 24;

    private static bool HasFiniteValue(PanelSample s) => s.Value.HasValue && double.IsFinite(s.Value.Value);

    /// <summary>Indices of <paramref name="samples"/> sorted low to high by value; samples with no
    /// (finite) value come last, among themselves by label then weight.</summary>
    public static IReadOnlyList<int> SortByValue(IReadOnlyList<PanelSample> samples)
    {
        return Enumerable.Range(0, samples.Count)
            .OrderBy(i => HasFiniteValue(samples[i]) ? 0 : 1)
            .ThenBy(i => HasFiniteValue(samples[i]) ? samples[i].Value!.Value : 0.0)
            .ThenBy(i => samples[i].PresetLabel ?? "", StringComparer.Ordinal)
            .ThenBy(i => samples[i].Weight)
            .ToList();
    }

    /// <summary>
    /// Picks <paramref name="count"/> samples at even quantiles of the value -- sorted rank
    /// <c>floor((i + 0.5) / N * M)</c> for <c>i = 0..N-1</c> over the M samples with a finite value --
    /// and returns their indices low to high. A ladder over the whole population, for placing a
    /// continuum's cuts by eye.
    /// <para>Samples with no value are never picked: they have no place on the ladder. When N is at
    /// least M, every valued sample is returned. Ties sort by label then weight, so the pick is
    /// deterministic regardless of input order. N below 1 picks nothing.</para>
    /// </summary>
    public static IReadOnlyList<int> PickEvenlySpaced(IReadOnlyList<PanelSample> samples, int count)
    {
        var valued = SortByValue(samples).Where(i => HasFiniteValue(samples[i])).ToList();
        if (count <= 0 || valued.Count == 0) return Array.Empty<int>();
        if (count >= valued.Count) return valued;

        var picks = new List<int>(count);
        for (int i = 0; i < count; i++)
        {
            // Steps of M / N >= 1, so the floored ranks are strictly increasing: no repeats.
            int rank = (int)Math.Floor((i + 0.5) / count * valued.Count);
            picks.Add(valued[Math.Clamp(rank, 0, valued.Count - 1)]);
        }
        return picks;
    }

    /// <summary>
    /// Draws up to <paramref name="take"/> distinct samples uniformly at random (without replacement)
    /// and returns their indices in draw order. With <paramref name="onePerPreset"/>, at most one
    /// slice per preset label is drawn (a random one of its weights), so the sample covers as many
    /// different presets as possible. Fewer are returned when the population is smaller.
    /// <para>Used by the Show Sample window (<see cref="VM_DescriptorSample"/>). The caller owns
    /// <paramref name="rng"/>, so a fixed seed reproduces a draw.</para>
    /// </summary>
    public static IReadOnlyList<int> PickRandom(IReadOnlyList<PanelSample> samples, int take, Random rng, bool onePerPreset = false)
    {
        if (take <= 0 || samples.Count == 0) return Array.Empty<int>();
        var indices = Enumerable.Range(0, samples.Count).ToArray();
        // Full Fisher-Yates shuffle: the one-per-preset filter below may skip arbitrarily many.
        for (int i = indices.Length - 1; i > 0; i--)
        {
            int j = rng.Next(i + 1);
            (indices[i], indices[j]) = (indices[j], indices[i]);
        }

        var picks = new List<int>(Math.Min(take, indices.Length));
        var seenLabels = new HashSet<string>(StringComparer.Ordinal);
        foreach (int i in indices)
        {
            if (picks.Count >= take) break;
            if (onePerPreset && !seenLabels.Add(samples[i].PresetLabel ?? "")) continue;
            picks.Add(i);
        }
        return picks;
    }

    /// <summary>Number of pages for <paramref name="total"/> items (at least 1, so an empty Panel
    /// still reads "page 1 / 1").</summary>
    public static int PageCount(int total, int pageSize = DefaultPageSize)
    {
        pageSize = Math.Max(1, pageSize);
        return Math.Max(1, (Math.Max(0, total) + pageSize - 1) / pageSize);
    }

    /// <summary>Final index of an item dragged from <paramref name="from"/> and dropped at insertion
    /// point <paramref name="insertIndex"/> (an index into the list before the item is removed, as
    /// drag-drop handlers report it): one less when inserting after the original position, since
    /// removing the item first shifts everything after it.</summary>
    public static int MoveTarget(int from, int insertIndex, int count)
    {
        int to = insertIndex > from ? insertIndex - 1 : insertIndex;
        return Math.Clamp(to, 0, Math.Max(0, count - 1));
    }

    /// <summary>
    /// The Panel's Copy Order text: a <c>#</c> header, then one <c>label | weight</c> line per slice
    /// in order, with <c>| aliases: ...</c> appended for an alias family. This is the annotation
    /// queue's plain-text worklist format (<see cref="AnnotationCaseList"/>), so the copied order can
    /// be pasted back as a List queue, and is trivial to read from a script.
    /// </summary>
    public static string FormatOrder(string header, IEnumerable<(string PresetLabel, int Weight, IReadOnlyList<string> Aliases)> entries)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append("# ").AppendLine(header);
        foreach (var (label, weight, aliases) in entries)
        {
            sb.Append(label).Append(" | ").Append(weight);
            if (aliases != null && aliases.Count > 0) sb.Append(" | aliases: ").Append(string.Join(", ", aliases));
            sb.AppendLine();
        }
        return sb.ToString();
    }

    /// <summary>Show Sample's multi-value label: "Also: A + B" for the values a slice carries in the
    /// Category besides <paramref name="currentValue"/> (ordinal order, no duplicates), or empty when
    /// it carries no others.</summary>
    public static string FormatOtherValues(IEnumerable<string> values, string currentValue)
    {
        var others = values
            .Where(v => !string.IsNullOrEmpty(v) && !string.Equals(v, currentValue, StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(v => v, StringComparer.Ordinal)
            .ToList();
        return others.Count == 0 ? "" : "Also: " + string.Join(" + ", others);
    }

    /// <summary>The (start, count) item range of <paramref name="pageIndex"/> (0-based, clamped into
    /// range) for <paramref name="total"/> items.</summary>
    public static (int Start, int Count) PageRange(int total, int pageIndex, int pageSize = DefaultPageSize)
    {
        total = Math.Max(0, total);
        pageSize = Math.Max(1, pageSize);
        int page = Math.Clamp(pageIndex, 0, PageCount(total, pageSize) - 1);
        int start = page * pageSize;
        return (start, Math.Min(pageSize, total - start));
    }
}
