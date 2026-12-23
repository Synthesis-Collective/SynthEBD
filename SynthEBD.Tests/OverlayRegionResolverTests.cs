using System;
using System.Collections.Generic;
using FluentAssertions;
using SynthEBD;
using Xunit;
using Vector3 = OpenTK.Mathematics.Vector3;

namespace SynthEBD.Tests;

/// <summary>
/// Covers <see cref="OverlayRegionResolver"/>, which resolves the regions behind the image windows' "Show
/// measurements" overlays against the scene being drawn: a body that is not loaded yet must not leave the
/// region unresolved for later scenes, and ratios must pull in their operands' regions.
/// </summary>
public class OverlayRegionResolverTests
{
    private static readonly Vector3[] CubePositions =
    {
        new(0, 0, 0), new(2, 0, 0), new(2, 2, 0), new(0, 2, 0),
        new(0, 0, 2), new(2, 0, 2), new(2, 2, 2), new(0, 2, 2),
    };

    private static readonly int[] CubeTriangles =
    {
        1,2,6, 1,6,5,  0,4,7, 0,7,3,  3,7,6, 3,6,2,
        0,1,5, 0,5,4,  4,5,6, 4,6,7,  0,3,2, 0,2,1,
    };

    private static NamedRegion Region(string name, int definingWeight = -1) => new()
    {
        Name = name, ShapeName = "Body", DefiningWeight = definingWeight,
        BoxMinX = -1, BoxMinY = -1, BoxMinZ = -1, BoxMaxX = 3, BoxMaxY = 3, BoxMaxZ = 3,
    };

    [Fact]
    public void BodyNotLoadedYet_IsNotRemembered_SoALaterSceneResolves()
    {
        var resolver = new OverlayRegionResolver(new[] { Region("r") }, 0);

        resolver.Resolve(new[] { "r" }, (_, _) => null, _ => null).Should().BeEmpty();
        resolver.Resolve(new[] { "r" }, (_, _) => CubePositions, _ => null).Should().BeEmpty();

        var loaded = resolver.Resolve(new[] { "r" }, (_, _) => CubePositions, _ => CubeTriangles);
        loaded.Should().ContainKey("r");
        loaded["r"].IsValid.Should().BeTrue(loaded["r"].Diagnostic);
        loaded["r"].ShapeName.Should().Be("Body");
    }

    [Fact]
    public void SameTopology_ReusesTheResolvedRegion()
    {
        var resolver = new OverlayRegionResolver(new[] { Region("r") }, 0);
        var first = resolver.Resolve(new[] { "r" }, (_, _) => CubePositions, _ => CubeTriangles)["r"];
        resolver.Resolve(new[] { "r" }, (_, _) => CubePositions, _ => CubeTriangles)["r"].Should().BeSameAs(first);
    }

    [Theory]
    [InlineData(100, 100)]
    [InlineData(-1, 30)]
    public void ResolvesAtDefiningWeight_ElseTheFallback(int definingWeight, int expected)
    {
        var weights = new List<int>();
        new OverlayRegionResolver(new[] { Region("r", definingWeight) }, 30)
            .Resolve(new[] { "r" }, (_, w) => { weights.Add(w); return CubePositions; }, _ => CubeTriangles);
        weights.Should().Equal(expected);
    }

    [Fact]
    public void UnknownRegion_IsLeftOut()
        => new OverlayRegionResolver(new[] { Region("r") }, 0)
            .Resolve(new[] { "other" }, (_, _) => CubePositions, _ => CubeTriangles).Should().BeEmpty();

    [Fact]
    public void CollectRegionNames_FollowsRatiosAndRegionKeyVertices_AndStopsAtCycles()
    {
        VM_BodyTypeProfile.MeasurementLineSpec Spec(MeasurementKind kind, string a = "", string region = "", string refA = "", string refB = "")
            => new(kind, a, "", "", "", MeasurementAxis.X, null, null, RegionRefName: region, MeasurementRefA: refA, MeasurementRefB: refB);
        var specs = new Dictionary<string, VM_BodyTypeProfile.MeasurementLineSpec>
        {
            ["girth"] = Spec(MeasurementKind.Girth, region: "Waist"),
            ["width"] = Spec(MeasurementKind.PointDistance, a: "Side"),
            ["ratio"] = Spec(MeasurementKind.MeasurementRatio, refA: "girth", refB: "width"),
            ["loop"] = Spec(MeasurementKind.MeasurementRatio, refA: "loop", refB: "ratio"),
            ["unrelated"] = Spec(MeasurementKind.RegionVolume, region: "Bust"),
        };
        var keyVerts = new Dictionary<string, NamedKeyVertex>
        {
            ["Side"] = new() { Name = "Side", Strategy = KeyVertexStrategy.Region, RegionRefName = "Hip" },
        };

        OverlayRegionResolver.CollectRegionNames(new[] { "loop" }, specs, keyVerts)
            .Should().BeEquivalentTo("Waist", "Hip");
    }

    [Fact]
    public void FindMissingShapes_NamesTheShapesTheLoadedBodyLacks()
    {
        VM_BodyTypeProfile.MeasurementLineSpec Spec(MeasurementKind kind, string a = "", string region = "", string refA = "", string refB = "")
            => new(kind, a, "", "", "", MeasurementAxis.Z, null, null, RegionRefName: region, MeasurementRefA: refA, MeasurementRefB: refB);
        var specs = new Dictionary<string, VM_BodyTypeProfile.MeasurementLineSpec>
        {
            ["line"] = Spec(MeasurementKind.AxisDistance, a: "Navel"),
            ["volume"] = Spec(MeasurementKind.RegionVolume, region: "r"),
            ["ratio"] = Spec(MeasurementKind.MeasurementRatio, refA: "line", refB: "volume"),
        };
        var keyVerts = new Dictionary<string, NamedKeyVertex>
        {
            ["Navel"] = new() { Name = "Navel", ShapeName = "CBBE", Strategy = KeyVertexStrategy.BoundingBox },
        };
        var resolver = new OverlayRegionResolver(new[] { Region("r") }, 0);

        resolver.FindMissingShapes(new[] { "line" }, specs, keyVerts, new[] { "3BA", "Head" }).Should().Equal("CBBE");
        resolver.FindMissingShapes(new[] { "ratio" }, specs, keyVerts, new[] { "3BA" }).Should().Equal("Body", "CBBE");
        resolver.FindMissingShapes(new[] { "ratio" }, specs, keyVerts, new[] { "CBBE", "Body" }).Should().BeEmpty();
    }
}
