using FluentAssertions;
using SkyRender.Character;
using Xunit;

namespace SynthEBD.Tests;

/// <summary>Which preview scene a Body Type Profile image window renders a tile on, by tile weight.</summary>
public class ThumbnailSceneSetTests
{
    private static SceneInputsSnapshot Scene(string bodyPath) => new(
        new ResolvedNpcMeshPaths { BodyMeshPath = bodyPath },
        null, null, null, null, 0, null, null, (0, 0, 0), null, null, false, false);

    [Theory]
    [InlineData(0, 0)]      // exact
    [InlineData(100, 100)]  // exact
    [InlineData(25, 0)]     // tie between 0 and 50 goes to the lower weight
    [InlineData(40, 50)]    // nearest
    [InlineData(90, 100)]   // nearest
    [InlineData(-5, 0)]     // out of range clamps to the nearest end
    public void NearestWeight_PicksExactThenClosest(int weight, int expected)
    {
        ThumbnailSceneSet.NearestWeight(new[] { 100, 0, 50 }, weight).Should().Be(expected);
    }

    [Fact]
    public void NearestWeight_NothingAvailable_ReturnsNull()
    {
        ThumbnailSceneSet.NearestWeight(Array.Empty<int>(), 50).Should().BeNull();
    }

    [Fact]
    public void For_WithoutPerWeightScenes_ReturnsBase()
    {
        var baseScene = Scene("base");
        var set = new ThumbnailSceneSet(baseScene);

        set.For(0).Should().BeSameAs(baseScene);
        set.ResolvedWeight(0).Should().BeNull();
    }

    [Fact]
    public void For_UsesTheWeightsOwnSceneAndFallsBackToTheNearest()
    {
        var baseScene = Scene("base");
        var w0 = Scene("w0");
        var w100 = Scene("w100");
        var set = new ThumbnailSceneSet(baseScene, new Dictionary<int, SceneInputsSnapshot> { [0] = w0, [100] = w100 });

        set.For(0).Should().BeSameAs(w0);
        set.For(100).Should().BeSameAs(w100);
        set.For(75).Should().BeSameAs(w100);
        set.For(25).Should().BeSameAs(w0);
        set.ResolvedWeight(75).Should().Be(100);
    }
}
