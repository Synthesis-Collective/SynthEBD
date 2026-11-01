using System.Collections.Generic;
using FluentAssertions;
using OpenTK.Mathematics;
using SynthEBD;
using Xunit;

namespace SynthEBD.Tests;

/// <summary>
/// <see cref="KeyVertexStrategy.Coordinate"/> key vertices resolve to the closest point on the zeroed surface
/// when triangles are available (<see cref="MeasurementMath.ResolveCoordinateAnchor"/>): a stored position on a
/// vertex behaves exactly as before, one between vertices (a profile carried over from another body type's
/// mesh) is read on the deformed mesh as the same barycentric blend instead of snapping to a vertex.
/// </summary>
public class CoordinateSurfacePointTests
{
    // Unit square in the XY plane split into two triangles: (0,1,2) and (0,2,3).
    private static readonly Vector3[] Zeroed =
    {
        new(0f, 0f, 0f), new(1f, 0f, 0f), new(1f, 1f, 0f), new(0f, 1f, 0f),
    };
    private static readonly int[] Tris = { 0, 1, 2, 0, 2, 3 };

    private static NamedKeyVertex CoordKv(string name, float x, float y, float z, int hint = -1) => new()
    {
        Name = name,
        ShapeName = "S",
        Strategy = KeyVertexStrategy.Coordinate,
        CoordX = x,
        CoordY = y,
        CoordZ = z,
        VertexIndex = hint,
    };

    private static float Distance(NamedKeyVertex a, NamedKeyVertex b, Vector3[] deformed, bool withTriangles)
    {
        var map = new Dictionary<string, NamedKeyVertex> { [a.Name] = a, [b.Name] = b };
        var def = new MeasurementDefinition
        {
            Name = "d",
            Kind = MeasurementKind.PointDistance,
            VertexRefNames = new List<string> { a.Name, b.Name },
        };
        MeasurementMath.VertexLookup lookup = (_, idx) => idx >= 0 && idx < deformed.Length ? deformed[idx] : null;
        MeasurementMath.TryEvaluate(def, map, lookup, null, null, null, _ => Zeroed,
            withTriangles ? _ => Tris : null, out float v).Should().BeTrue();
        return v;
    }

    [Fact]
    public void Anchor_OnVertex_IsThatVertexAtFullWeight()
    {
        var anchor = MeasurementMath.ResolveCoordinateAnchor(Zeroed, Tris, new Vector3(1f, 1f, 0f));
        anchor.Should().Be(MeasurementMath.CoordinateAnchor.AtVertex(2));
    }

    [Fact]
    public void Anchor_InsideTriangle_GivesBarycentricWeights()
    {
        var p = new Vector3(0.75f, 0.25f, 0f); // inside (0,1,2): 0.25*v0 + 0.5*v1 + 0.25*v2
        var a = MeasurementMath.ResolveCoordinateAnchor(Zeroed, Tris, p);
        (a.A, a.B, a.C).Should().Be((0, 1, 2));
        a.Wa.Should().BeApproximately(0.25f, 1e-5f);
        a.Wb.Should().BeApproximately(0.5f, 1e-5f);
        a.Wc.Should().BeApproximately(0.25f, 1e-5f);
        a.Dominant.Should().Be(1);
    }

    [Fact]
    public void Anchor_OffSurface_ProjectsOntoTheClosestPoint()
    {
        // 0.3 above the plane: the closest surface point is straight below it.
        var a = MeasurementMath.ResolveCoordinateAnchor(Zeroed, Tris, new Vector3(0.25f, 0.6f, 0.3f));
        var q = a.Wa * Zeroed[a.A] + a.Wb * Zeroed[a.B] + a.Wc * Zeroed[a.C];
        (q - new Vector3(0.25f, 0.6f, 0f)).Length.Should().BeLessThan(1e-5f);
    }

    [Fact]
    public void Anchor_NoTriangles_FallsBackToNearestVertex()
    {
        MeasurementMath.ResolveCoordinateAnchor(Zeroed, null, new Vector3(0.75f, 0.25f, 0f))
            .Should().Be(MeasurementMath.CoordinateAnchor.AtVertex(1));
    }

    [Fact]
    public void TryEvaluate_OnVertexCoords_MatchNearestVertexBehaviour()
    {
        // Every in-app pick sits on a vertex: with or without triangles, the result is the same.
        var deformed = new[] { new Vector3(0f, 0f, 0f), new Vector3(3f, 0f, 0f), new Vector3(3f, 2f, 0f), new Vector3(0f, 2f, 0f) };
        float withTris = Distance(CoordKv("A", 0f, 0f, 0f, hint: 0), CoordKv("B", 1f, 1f, 0f, hint: 2), deformed, true);
        float without = Distance(CoordKv("A", 0f, 0f, 0f, hint: 0), CoordKv("B", 1f, 1f, 0f, hint: 2), deformed, false);
        withTris.Should().Be(without);
        withTris.Should().BeApproximately(MathF.Sqrt(13f), 1e-5f);
    }

    [Fact]
    public void TryEvaluate_BetweenVertices_ReadsTheDeformedBlendNotASnappedVertex()
    {
        // The square stretches 4x along X. A point at x = 0.4 on the bottom edge must land at x = 1.6, not at
        // the nearest vertex (x = 0 -> 0, the old snap).
        var deformed = new[] { new Vector3(0f, 0f, 0f), new Vector3(4f, 0f, 0f), new Vector3(4f, 1f, 0f), new Vector3(0f, 1f, 0f) };
        var a = CoordKv("A", 0f, 0f, 0f, hint: 0);
        var b = CoordKv("B", 0.4f, 0f, 0f);
        Distance(a, b, deformed, true).Should().BeApproximately(1.6f, 1e-5f);
        Distance(CoordKv("A", 0f, 0f, 0f, hint: 0), CoordKv("B", 0.4f, 0f, 0f), deformed, false)
            .Should().BeApproximately(0f, 1e-6f, "without triangles the old nearest-vertex snap applies");
        b.VertexIndex.Should().Be(0, "the dominant vertex is cached for marker display");
    }

    [Fact]
    public void ClosestPointOnTriangle_RegionsAreCorrect()
    {
        var (a, b, c) = (new Vector3(0, 0, 0), new Vector3(2, 0, 0), new Vector3(0, 2, 0));
        MeasurementMath.ClosestPointOnTriangle(new Vector3(-1, -1, 0), a, b, c).Point.Should().Be(a);
        MeasurementMath.ClosestPointOnTriangle(new Vector3(1, -1, 0), a, b, c).Point.Should().Be(new Vector3(1, 0, 0));
        var hyp = MeasurementMath.ClosestPointOnTriangle(new Vector3(2, 2, 0), a, b, c);
        (hyp.Point - new Vector3(1, 1, 0)).Length.Should().BeLessThan(1e-6f);
        (hyp.Wb + hyp.Wc).Should().BeApproximately(1f, 1e-6f);
    }
}
