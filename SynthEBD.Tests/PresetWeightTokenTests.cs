using FluentAssertions;
using SynthEBD;
using Xunit;

namespace SynthEBD.Tests;

public class PresetWeightTokenTests
{
    [Theory]
    [InlineData("ClaudeTest_03_Band_HiVol2@25", "ClaudeTest_03_Band_HiVol2", 25)]
    [InlineData("  Preset Name @ 100 ", "Preset Name", 100)]
    [InlineData("Odd@Name@0", "Odd@Name", 0)]
    public void ParsesNameAndWeight(string text, string name, int weight)
    {
        PresetWeightToken.TryParse(text, out var parsedName, out var parsedWeight).Should().BeTrue();
        parsedName.Should().Be(name);
        parsedWeight.Should().Be(weight);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("NoWeight")]
    [InlineData("Trailing@")]
    [InlineData("@25")]
    [InlineData("Name@abc")]
    [InlineData("Name@101")]
    [InlineData("Name@-5")]
    [InlineData("Name@2.5")]
    public void RejectsNonTokens(string? text)
    {
        PresetWeightToken.TryParse(text, out _, out _).Should().BeFalse();
    }
}
