namespace SynthEBD;

/// <summary>
/// Resolves a Body Type Profile's regions for the measurement overlays of the image windows (Show Spread,
/// Show Sample, the annotation Panel), against the body of the scene being drawn.
///
/// <para><b>Why not up front.</b> A viewer has no body geometry until its scene commits on a render tick,
/// some time after its load call returns. Resolving once from the editor's viewer as a window opened
/// therefore found nothing whenever no preview had finished loading, and every overlay that needs a region
/// (volumes, girths, belly profiles, lines ending on a Region key vertex) stayed blank for that window's
/// lifetime. A scene being drawn always has its body.</para>
///
/// <para>A region is resolved once per body topology and reused: its vertex set is the same for every
/// preset and weight. A body with no geometry for the region is not remembered, so a later scene can still
/// resolve it. Thread-safe: images resolve on the render thread, live tiles on the UI thread.</para>
/// </summary>
internal sealed class OverlayRegionResolver
{
    private readonly Dictionary<string, NamedRegion> _regions = new(StringComparer.Ordinal);
    private readonly int _fallbackWeight;
    private readonly Dictionary<(string Region, int VertexCount), RegionVolumeEvaluator.ResolvedRegion> _resolved = new();
    private readonly object _lock = new();

    /// <param name="regions">Region definitions, owned by this resolver; the first of a name wins.</param>
    /// <param name="fallbackWeight">Weight to resolve a region at when it has no defining weight.</param>
    internal OverlayRegionResolver(IEnumerable<NamedRegion> regions, int fallbackWeight)
    {
        foreach (var r in regions)
        {
            if (!string.IsNullOrEmpty(r?.Name)) _regions.TryAdd(r.Name, r);
        }
        _fallbackWeight = fallbackWeight;
    }

    /// <summary>The regions in <paramref name="names"/> that resolve on the given body, by name.</summary>
    /// <param name="zeroedPositions">A shape's sliders-0 positions at a weight; null when not loaded.</param>
    /// <param name="indices">A shape's triangle indices; null when not loaded.</param>
    internal IReadOnlyDictionary<string, RegionVolumeEvaluator.ResolvedRegion> Resolve(
        IEnumerable<string> names,
        Func<string, int, OpenTK.Mathematics.Vector3[]?> zeroedPositions,
        Func<string, int[]?> indices)
    {
        var result = new Dictionary<string, RegionVolumeEvaluator.ResolvedRegion>(StringComparer.Ordinal);
        foreach (var name in names)
        {
            if (result.ContainsKey(name) || !_regions.TryGetValue(name, out var region)) continue;
            var positions = zeroedPositions(region.ShapeName, region.DefiningWeight >= 0 ? region.DefiningWeight : _fallbackWeight);
            if (positions == null || positions.Length == 0) continue;
            lock (_lock)
            {
                var key = (name, positions.Length);
                if (!_resolved.TryGetValue(key, out var resolved))
                {
                    var triangles = indices(region.ShapeName);
                    if (triangles == null || triangles.Length < 3) continue;
                    resolved = RegionVolumeEvaluator.ResolveRegions(new[] { region }, _ => positions, _ => triangles)
                        .Values.FirstOrDefault();
                    if (resolved == null) continue;
                    _resolved[key] = resolved;
                }
                result[name] = resolved;
            }
        }
        return result;
    }

    /// <summary>Every region the overlays of <paramref name="measurementNames"/> read, following ratios
    /// into their operands.</summary>
    internal static IReadOnlyList<string> CollectRegionNames(IEnumerable<string> measurementNames,
        IReadOnlyDictionary<string, VM_BodyTypeProfile.MeasurementLineSpec> specsByName,
        IReadOnlyDictionary<string, NamedKeyVertex> keyVertsByName)
    {
        var regions = new HashSet<string>(StringComparer.Ordinal);
        foreach (var spec in ExpandSpecs(measurementNames, specsByName))
        {
            regions.UnionWith(VM_BodyTypeProfile.CollectMeasurementRegionNames(spec, keyVertsByName));
        }
        return regions.ToList();
    }

    /// <summary>The body shapes the overlays of <paramref name="measurementNames"/> are measured on that
    /// <paramref name="loadedShapes"/> lacks. Shape names differ between body types, so a non-empty result
    /// means the scene's body is not the one the profile was written for, and those overlays draw nothing.</summary>
    internal IReadOnlyList<string> FindMissingShapes(IEnumerable<string> measurementNames,
        IReadOnlyDictionary<string, VM_BodyTypeProfile.MeasurementLineSpec> specsByName,
        IReadOnlyDictionary<string, NamedKeyVertex> keyVertsByName,
        ICollection<string> loadedShapes)
    {
        var needed = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var spec in ExpandSpecs(measurementNames, specsByName))
        {
            foreach (var region in VM_BodyTypeProfile.CollectMeasurementRegionNames(spec, keyVertsByName))
            {
                if (_regions.TryGetValue(region, out var r)) needed.Add(r.ShapeName ?? "");
            }
            foreach (var vertexRef in new[] { spec.VertexRefA, spec.VertexRefB, spec.VertexRefC, spec.VertexRefD })
            {
                if (!string.IsNullOrEmpty(vertexRef) && keyVertsByName.TryGetValue(vertexRef, out var kv)
                    && kv.Strategy != KeyVertexStrategy.Region) needed.Add(kv.ShapeName ?? "");
            }
        }
        needed.Remove("");
        return needed.Where(s => !loadedShapes.Contains(s)).ToList();
    }

    /// <summary>The specs of <paramref name="measurementNames"/> with each ratio replaced by its operands.</summary>
    private static IEnumerable<VM_BodyTypeProfile.MeasurementLineSpec> ExpandSpecs(IEnumerable<string> measurementNames,
        IReadOnlyDictionary<string, VM_BodyTypeProfile.MeasurementLineSpec> specsByName)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>(measurementNames);
        while (pending.Count > 0)
        {
            var name = pending.Pop();
            if (string.IsNullOrEmpty(name) || !visited.Add(name) || !specsByName.TryGetValue(name, out var spec)) continue;
            if (spec.Kind == MeasurementKind.MeasurementRatio)
            {
                pending.Push(spec.MeasurementRefA);
                pending.Push(spec.MeasurementRefB);
            }
            else
            {
                yield return spec;
            }
        }
    }
}
