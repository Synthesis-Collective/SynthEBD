using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Newtonsoft.Json;
using OpenTK.Mathematics;
using Xunit;

namespace SynthEBD.Tests;

/// <summary>
/// <see cref="BaseMeshAnchorCheck"/> must tell a body apart from another build of the same topology, which is
/// what vertex counts cannot do: a body built from a preset has the zeroed body's layout but different positions.
/// </summary>
public class BaseMeshAnchorCheckTests
{
    private const string Shape = "3BA";
    private const int VertexCount = 1000;

    private static Vector3[] Body(float offset = 0f)
        => Enumerable.Range(0, VertexCount).Select(i => new Vector3(i * 0.01f + offset, i * 0.02f, i * -0.03f)).ToArray();

    private static Func<string, int, Vector3[]?> Source(Vector3[] atWeight0, Vector3[] atWeight100, string shape = Shape)
        => (name, weight) => name != shape ? null : weight == 0 ? atWeight0 : atWeight100;

    private static List<BaseMeshAnchor> Reference() => BaseMeshAnchorCheck.Capture(Shape, Source(Body(), Body(0.5f)));

    [Fact]
    public void Capture_SpreadsDistinctAnchorsAcrossTheShape()
    {
        var anchors = Reference();

        anchors.Should().HaveCount(BaseMeshAnchorCheck.AnchorCount);
        anchors.Select(a => a.VertexIndex).Should().OnlyHaveUniqueItems().And.BeInAscendingOrder();
        anchors[0].VertexIndex.Should().BeLessThan(VertexCount / 4);
        anchors[^1].VertexIndex.Should().BeGreaterThan(VertexCount * 3 / 4);
    }

    [Fact]
    public void Capture_WithoutPositions_ReturnsNoAnchors()
    {
        BaseMeshAnchorCheck.Capture(Shape, (_, _) => null).Should().BeEmpty();
        BaseMeshAnchorCheck.Capture(null, Source(Body(), Body())).Should().BeEmpty();
    }

    [Fact]
    public void Compare_SameBody_Matches()
    {
        var result = BaseMeshAnchorCheck.Compare(Reference(), Source(Body(), Body(0.5f)));

        result.Matches.Should().BeTrue();
        result.CheckedCount.Should().Be(BaseMeshAnchorCheck.AnchorCount);
        result.MovedCount.Should().Be(0);
    }

    [Fact]
    public void Compare_OffsetWithinTolerance_Matches()
    {
        BaseMeshAnchorCheck.Compare(Reference(), Source(Body(0.01f), Body(0.51f))).Matches.Should().BeTrue();
    }

    [Fact]
    public void Compare_BodyBuiltFromAPreset_IsFlagged()
    {
        var result = BaseMeshAnchorCheck.Compare(Reference(), Source(Body(0.3f), Body(0.8f)));

        result.Matches.Should().BeFalse();
        result.MovedCount.Should().Be(BaseMeshAnchorCheck.AnchorCount);
        result.MaxOffset.Should().BeApproximately(0.3f, 0.001f);
    }

    [Fact]
    public void Compare_OnlyTheHeavyEndpointDiffers_IsFlagged()
    {
        BaseMeshAnchorCheck.Compare(Reference(), Source(Body(), Body(0.9f))).Matches.Should().BeFalse();
    }

    [Fact]
    public void Compare_ShapeNotLoaded_IsFlagged()
    {
        var result = BaseMeshAnchorCheck.Compare(Reference(), Source(Body(), Body(0.5f), "OtherBody"));

        result.Matches.Should().BeFalse();
        result.MovedCount.Should().Be(BaseMeshAnchorCheck.AnchorCount);
    }

    [Fact]
    public void Compare_FewerVerticesThanTheAnchorsReference_IsFlagged()
    {
        var shorter = Body().Take(10).ToArray();

        BaseMeshAnchorCheck.Compare(Reference(), Source(shorter, shorter)).Matches.Should().BeFalse();
    }

    [Fact]
    public void Compare_NoAnchors_Matches()
    {
        BaseMeshAnchorCheck.Compare(new List<BaseMeshAnchor>(), Source(Body(), Body())).Matches.Should().BeTrue();
        BaseMeshAnchorCheck.Compare(null, Source(Body(), Body())).Matches.Should().BeTrue();
    }

    [Fact]
    public void AcceptedBody_BecomesTheNewReference()
    {
        var replacement = Source(Body(0.3f), Body(0.8f));
        BaseMeshAnchorCheck.Compare(Reference(), replacement).Matches.Should().BeFalse();

        var accepted = BaseMeshAnchorCheck.Capture(Shape, replacement);

        BaseMeshAnchorCheck.Compare(accepted, replacement).Matches.Should().BeTrue();
        BaseMeshAnchorCheck.Compare(accepted, Source(Body(), Body(0.5f))).Matches.Should().BeFalse();
    }

    [Fact]
    public void ChooseShape_PrefersTheLargestMeasuredShape()
    {
        var profile = new BodyTypeProfile();
        profile.KeyVertices.Add(new NamedKeyVertex { Name = "a", ShapeName = "Hands" });
        profile.KeyVertices.Add(new NamedKeyVertex { Name = "b", ShapeName = Shape });
        var counts = new Dictionary<string, int> { ["Outfit"] = 90000, [Shape] = 18436, ["Hands"] = 2000 };

        BaseMeshAnchorCheck.ChooseShape(counts, profile, _ => true).Should().Be(Shape);
    }

    [Fact]
    public void ChooseShape_NewProfile_UsesTheLargestDeformableShape()
    {
        var counts = new Dictionary<string, int> { ["Hair"] = 90000, [Shape] = 18436, ["Hands"] = 2000 };

        BaseMeshAnchorCheck.ChooseShape(counts, new BodyTypeProfile(), name => name != "Hair").Should().Be(Shape);
    }

    [Fact]
    public void ChooseShape_NothingDeformable_ReturnsNull()
    {
        var counts = new Dictionary<string, int> { [Shape] = 18436 };

        BaseMeshAnchorCheck.ChooseShape(counts, new BodyTypeProfile(), _ => false).Should().BeNull();
    }

    [Fact]
    public void Anchors_SurviveTheProfileJsonRoundTrip()
    {
        var profile = new BodyTypeProfile { BaseMeshAnchors = Reference() };

        var restored = JsonConvert.DeserializeObject<BodyTypeProfile>(JsonConvert.SerializeObject(profile))!;

        BaseMeshAnchorCheck.Compare(restored.BaseMeshAnchors, Source(Body(), Body(0.5f))).Matches.Should().BeTrue();
    }

    [Fact]
    public void ProfileFromBeforeAnchorsExisted_LoadsWithNone()
    {
        var restored = JsonConvert.DeserializeObject<BodyTypeProfile>("{\"Name\":\"Old\"}")!;

        restored.BaseMeshAnchors.Should().BeEmpty();
    }
}
