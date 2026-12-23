using System;
using System.Collections.Generic;
using FluentAssertions;
using SynthEBD;
using Xunit;

namespace SynthEBD.Tests;

/// <summary>Covers the "wrong body installed" decision: <see cref="BodyTypeSourceMeshes.IsInstalled"/>.</summary>
public class InstalledBodyMismatchTests
{
    private static Dictionary<string, int> Body(string shape, int count) => new(StringComparer.OrdinalIgnoreCase) { [shape] = count, ["Extra"] = 10 };
    private static readonly Dictionary<string, int> None = new();
    private static readonly Dictionary<string, int> Worn3Ba = Body("3BA", 18436);
    private static readonly Dictionary<string, int> Ube = Body("BaseShape", 30000);

    [Fact]
    public void AnotherBodyWins_IsAMismatch()
        => BodyTypeSourceMeshes.IsInstalled(new[] { Worn3Ba, null }, new[] { Body("CBBE", 7000) }, None, new[] { "CBBE" }).Should().BeFalse();

    [Fact]
    public void UbeAtItsOwnPath_IsInstalledBesideTheVanillaPathBody()
    {
        var winners = new[] { Worn3Ba, Ube };
        BodyTypeSourceMeshes.IsInstalled(winners, new[] { Body("BaseShape", 30000) }, None, new[] { "BaseShape" }).Should().BeTrue();
        BodyTypeSourceMeshes.IsInstalled(winners, new[] { Body("3BA", 18436) }, None, new[] { "3BA" }).Should().BeTrue();
    }

    [Fact]
    public void SameShapeNameWithAnotherVertexCount_IsAMismatch()
        => BodyTypeSourceMeshes.IsInstalled(new[] { Worn3Ba, Ube }, new[] { Body("BaseShape", 12000) }, None, new[] { "BaseShape" }).Should().BeFalse();

    [Fact]
    public void FingerprintMatch_IsEnough()
        => BodyTypeSourceMeshes.IsInstalled(new[] { Worn3Ba }, new[] { Body("3BA", 1) }, Body("3BA", 18436), new[] { "3BA" }).Should().BeTrue();

    [Fact]
    public void WithoutCounts_ShapeNamesDecide()
    {
        var noSources = Array.Empty<IReadOnlyDictionary<string, int>>();
        BodyTypeSourceMeshes.IsInstalled(new[] { Worn3Ba }, noSources, None, new[] { "CBBE" }).Should().BeFalse();
        BodyTypeSourceMeshes.IsInstalled(new[] { Worn3Ba }, noSources, None, new[] { "3BA" }).Should().BeTrue();
    }

    [Fact]
    public void NothingToCompare_IsUnknown()
    {
        var noSources = Array.Empty<IReadOnlyDictionary<string, int>>();
        BodyTypeSourceMeshes.IsInstalled(new Dictionary<string, int>?[] { null, null }, new[] { Body("CBBE", 7000) }, None, new[] { "CBBE" }).Should().BeNull();
        BodyTypeSourceMeshes.IsInstalled(new[] { Worn3Ba }, noSources, None, Array.Empty<string>()).Should().BeNull();
    }
}
