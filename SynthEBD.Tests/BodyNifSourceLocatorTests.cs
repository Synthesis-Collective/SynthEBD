using System;
using System.IO;
using FluentAssertions;
using Xunit;

namespace SynthEBD.Tests;

/// <summary>
/// <see cref="BodyNifSourceLocator"/> must name the mod whose file the game Data folder actually serves, even when
/// several mods hold a file at the same path.
/// </summary>
public sealed class BodyNifSourceLocatorTests : IDisposable
{
    private const string BodyDir = @"meshes\actors\character\character assets";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "SynthEBD_BodySource_" + Guid.NewGuid().ToString("N"));
    private string Data => Path.Combine(_root, "Data");
    private string Mods => Path.Combine(_root, "mods");
    private string Overwrite => Path.Combine(_root, "overwrite");

    public BodyNifSourceLocatorTests()
    {
        Directory.CreateDirectory(Data);
        Directory.CreateDirectory(Mods);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static string Put(string folder, string fileName, string content)
    {
        var path = Path.Combine(folder, BodyDir, fileName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private string PutInMod(string mod, string fileName, string content) => Put(Path.Combine(Mods, mod), fileName, content);

    private string ServeBody(string zero = "zeroed-0", string one = "zeroed-1")
    {
        Put(Data, "femalebody_1.nif", one);
        return Put(Data, "femalebody_0.nif", zero);
    }

    private void InstallBody(string mod, string zero = "zeroed-0", string one = "zeroed-1")
    {
        PutInMod(mod, "femalebody_0.nif", zero);
        PutInMod(mod, "femalebody_1.nif", one);
    }

    [Fact]
    public void NamesTheModWhoseFileIsServed_WhenSeveralModsShareThePath()
    {
        var nif = ServeBody();
        InstallBody("Zeroed Sliders");
        InstallBody("Stock Body", "stock-00", "stock-11");

        var info = BodyNifSourceLocator.Locate(nif, Data, Mods, null);

        info!.Text.Should().Be("Zeroed Sliders");
    }

    [Fact]
    public void SameSizeDifferentContent_IsNotAMatch()
    {
        var nif = ServeBody("aaaaaaaa", "bbbbbbbb");
        InstallBody("Lookalike", "aaaaaaaX", "bbbbbbbX");

        BodyNifSourceLocator.Locate(nif, Data, Mods, null).Text.Should().Be(BodyNifSourceLocator.UnknownLabel);
    }

    [Fact]
    public void IdenticalCopies_AreCountedAndListed()
    {
        var nif = ServeBody();
        InstallBody("Beta");
        InstallBody("Alpha");

        var info = BodyNifSourceLocator.Locate(nif, Data, Mods, null)!;

        info.Text.Should().Be("Alpha (+1 identical)");
        info.Detail.Should().Contain("Alpha, Beta");
    }

    [Fact]
    public void WeightVariantsFromDifferentMods_AreBothNamed()
    {
        var nif = ServeBody();
        PutInMod("Light", "femalebody_0.nif", "zeroed-0");
        PutInMod("Heavy", "femalebody_1.nif", "zeroed-1");

        BodyNifSourceLocator.Locate(nif, Data, Mods, null)!.Text
            .Should().Be("Light (femalebody_0), Heavy (femalebody_1)");
    }

    [Fact]
    public void FileInOverwrite_IsReported()
    {
        var nif = ServeBody();
        Put(Overwrite, "femalebody_0.nif", "zeroed-0");
        Put(Overwrite, "femalebody_1.nif", "zeroed-1");

        BodyNifSourceLocator.Locate(nif, Data, Mods, Overwrite)!.Text.Should().Be(BodyNifSourceLocator.OverwriteLabel);
    }

    [Fact]
    public void NifOutsideTheDataFolder_IsUnknown()
    {
        var extracted = Put(Path.Combine(_root, "temp"), "femalebody_0.nif", "zeroed-0");

        var info = BodyNifSourceLocator.Locate(extracted, Data, Mods, null);

        info.Text.Should().Be(BodyNifSourceLocator.UnknownLabel);
        info.Detail.Should().Contain(extracted);
    }

    [Fact]
    public void MissingModsFolder_IsUnknown()
    {
        var nif = ServeBody();

        BodyNifSourceLocator.Locate(nif, Data, Path.Combine(_root, "nowhere"), null).Text.Should().Be(BodyNifSourceLocator.UnknownLabel);
        BodyNifSourceLocator.Locate(nif, Data, "", null).Text.Should().Be(BodyNifSourceLocator.UnknownLabel);
    }

    [Fact]
    public void NoBodyLoaded_IsUnknown()
    {
        BodyNifSourceLocator.Locate(null, Data, Mods, null).Text.Should().Be(BodyNifSourceLocator.UnknownLabel);
    }

    [Fact]
    public void OneWeightVariantUnmatched_NamesItAsUnknown()
    {
        var nif = ServeBody();
        PutInMod("Light", "femalebody_0.nif", "zeroed-0");

        BodyNifSourceLocator.Locate(nif, Data, Mods, null).Text
            .Should().Be("Light (femalebody_0), Unknown (femalebody_1)");
    }

    [Fact]
    public void BodyWithoutWeightSuffix_IsLookedUpAlone()
    {
        var nif = Put(Data, "custombody.nif", "custom");
        PutInMod("Custom Body", "custombody.nif", "custom");

        BodyNifSourceLocator.Locate(nif, Data, Mods, null)!.Text.Should().Be("Custom Body");
    }

    [Fact]
    public void Mo2OverwriteFolder_IsFoundBesideTheModsFolder()
    {
        BodyNifSourceLocator.GetMo2OverwriteFolder(Mods).Should().BeNull();

        Directory.CreateDirectory(Overwrite);

        BodyNifSourceLocator.GetMo2OverwriteFolder(Mods + Path.DirectorySeparatorChar).Should().Be(Overwrite);
    }
}
