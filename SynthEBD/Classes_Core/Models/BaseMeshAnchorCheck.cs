using System;
using System.Collections.Generic;
using System.Linq;
using OpenTK.Mathematics;

namespace SynthEBD;

/// <summary>
/// One hidden reference point of a <see cref="BodyTypeProfile"/>: where a vertex of the body the profile was
/// scanned on sits with every slider at zero, at both weight endpoints. Stored in the profile's rule file and
/// never shown in the UI; <see cref="BaseMeshAnchorCheck"/> compares the loaded body against these before a scan
/// measures anything.
/// </summary>
public class BaseMeshAnchor
{
    public string ShapeName { get; set; } = "";
    public int VertexIndex { get; set; }
    public float X0 { get; set; }
    public float Y0 { get; set; }
    public float Z0 { get; set; }
    public float X100 { get; set; }
    public float Y100 { get; set; }
    public float Z100 { get; set; }
}

/// <summary>Outcome of comparing a loaded body against a profile's <see cref="BaseMeshAnchor"/>s.</summary>
/// <param name="Matches">True when every anchor is within <see cref="BaseMeshAnchorCheck.MaxAllowedOffset"/>.</param>
/// <param name="CheckedCount">Number of anchors compared.</param>
/// <param name="MovedCount">Anchors that moved too far, or whose vertex no longer exists on the loaded body.</param>
/// <param name="MaxOffset">Largest distance measured across the anchors that could be compared.</param>
public readonly record struct BaseMeshCheckResult(bool Matches, int CheckedCount, int MovedCount, float MaxOffset);

/// <summary>
/// Detects that the body being scanned is not the body a profile's measurements were taken on. Vertex counts
/// cannot show this: a body built from a preset has the same topology as a zeroed-sliders build of the same body
/// mod, only different positions, and measurements taken on it are offset by whatever that preset baked in.
/// </summary>
public static class BaseMeshAnchorCheck
{
    /// <summary>Anchors captured per profile, spread evenly across the shape's vertex list.</summary>
    public const int AnchorCount = 8;

    /// <summary>Largest offset, in mesh units, still treated as the same body. The same file reproduces its
    /// positions exactly, while a body built from a preset typically sits around 0.5 units away.</summary>
    public const float MaxAllowedOffset = 0.05f;

    /// <summary>The shape to anchor: the largest loaded shape the profile measures, or the largest loaded shape
    /// overall when it measures none yet (a newly created profile). Only shapes
    /// <paramref name="isDeformable"/> accepts qualify. Null when nothing qualifies.</summary>
    public static string? ChooseShape(IReadOnlyDictionary<string, int>? shapeVertexCounts, BodyTypeProfile? profile, Func<string, bool> isDeformable)
    {
        if (shapeVertexCounts == null || isDeformable == null) return null;
        var loaded = shapeVertexCounts.Where(kv => kv.Value > 0 && isDeformable(kv.Key)).ToList();
        var measured = MeasurementCacheStore.GetMeasuredShapeNames(profile);
        var candidates = loaded.Where(kv => measured.Contains(kv.Key)).ToList();
        if (candidates.Count == 0) candidates = loaded;
        return candidates
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => kv.Key)
            .FirstOrDefault();
    }

    /// <summary>Records <see cref="AnchorCount"/> points on <paramref name="shapeName"/> from its sliders-zero
    /// positions at weights 0 and 100. Empty when those positions are unavailable.</summary>
    public static List<BaseMeshAnchor> Capture(string? shapeName, Func<string, int, Vector3[]?> zeroedPositions)
    {
        var anchors = new List<BaseMeshAnchor>();
        if (string.IsNullOrEmpty(shapeName) || zeroedPositions == null) return anchors;
        var p0 = zeroedPositions(shapeName, 0);
        var p100 = zeroedPositions(shapeName, 100);
        if (p0 == null || p100 == null || p0.Length == 0 || p0.Length != p100.Length) return anchors;

        var indices = Enumerable.Range(0, AnchorCount)
            .Select(i => (int)((i + 0.5) * p0.Length / AnchorCount))
            .Distinct();
        foreach (int index in indices)
        {
            anchors.Add(new BaseMeshAnchor
            {
                ShapeName = shapeName,
                VertexIndex = index,
                X0 = p0[index].X,
                Y0 = p0[index].Y,
                Z0 = p0[index].Z,
                X100 = p100[index].X,
                Y100 = p100[index].Y,
                Z100 = p100[index].Z,
            });
        }
        return anchors;
    }

    /// <summary>Compares <paramref name="anchors"/> with the loaded body's sliders-zero positions. An anchor whose
    /// shape or vertex is missing counts as moved. No anchors means there is nothing to contradict, so it matches.</summary>
    public static BaseMeshCheckResult Compare(IReadOnlyList<BaseMeshAnchor>? anchors, Func<string, int, Vector3[]?> zeroedPositions)
    {
        if (anchors == null || anchors.Count == 0 || zeroedPositions == null) return new BaseMeshCheckResult(true, 0, 0, 0f);

        var byShape = new Dictionary<string, (Vector3[]? P0, Vector3[]? P100)>(StringComparer.OrdinalIgnoreCase);
        int moved = 0;
        float maxOffset = 0f;
        foreach (var anchor in anchors)
        {
            var shape = anchor.ShapeName ?? "";
            if (!byShape.TryGetValue(shape, out var positions))
            {
                positions = (zeroedPositions(shape, 0), zeroedPositions(shape, 100));
                byShape[shape] = positions;
            }

            int i = anchor.VertexIndex;
            if (positions.P0 == null || positions.P100 == null
                || i < 0 || i >= positions.P0.Length || i >= positions.P100.Length)
            {
                moved++;
                continue;
            }

            float offset = MathF.Max(
                (positions.P0[i] - new Vector3(anchor.X0, anchor.Y0, anchor.Z0)).Length,
                (positions.P100[i] - new Vector3(anchor.X100, anchor.Y100, anchor.Z100)).Length);
            maxOffset = MathF.Max(maxOffset, offset);
            if (offset > MaxAllowedOffset) moved++;
        }
        return new BaseMeshCheckResult(moved == 0, anchors.Count, moved, maxOffset);
    }
}
