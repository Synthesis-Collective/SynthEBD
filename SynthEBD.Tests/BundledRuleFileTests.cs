using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using SynthEBD;
using Xunit;

namespace SynthEBD.Tests;

/// <summary>
/// Tests for the default rule files shipped in <c>InternalData\FirstLaunchResources\Body Type Rules</c>: when they are
/// installed (<see cref="SettingsIO_BodyTypeRules.ShouldInstallBundledRuleFiles"/>), that installing never overwrites or
/// shadows a user's file, that the descriptors they use are added silently, and that the shipped CBBE 3BA file is sound.
/// </summary>
public class BundledRuleFileTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "SynthEBD_BundledRules_" + Guid.NewGuid().ToString("N"));
    private string Bundled => Path.Combine(_root, "bundled");
    private string Rules => Path.Combine(_root, "Body Type Rules");

    public BundledRuleFileTests() => Directory.CreateDirectory(Bundled);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private static string ShippedDirectory =>
        Path.Combine(AppContext.BaseDirectory, "InternalData", "FirstLaunchResources", "Body Type Rules");

    private static BodyTypeRuleSet RuleFile(string bodyType, params (string Category, string[] Values)[] definitions) => new()
    {
        Name = bodyType,
        BodyTypeName = bodyType,
        MeasurementProfile = new BodyTypeProfile { Name = bodyType, BodyTypeName = bodyType },
        DescriptorDefinitions = definitions.Select(d => new BodyShapeDescriptorShell
        {
            Category = d.Category,
            CategoryDescription = d.Category + " description",
            Descriptors = d.Values.Select(v => new BodyShapeDescriptor
            {
                ID = new BodyShapeDescriptor.LabelSignature { Category = d.Category, Value = v },
                ValueDescription = v + " description",
            }).ToList(),
        }).ToList(),
    };

    private static string Write(string directory, string fileName, BodyTypeRuleSet ruleSet)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, fileName);
        File.WriteAllText(path, JSONhandler<BodyTypeRuleSet>.Serialize(ruleSet, out _, out _));
        return path;
    }

    private static List<string> Values(Settings_OBody settings, string category) =>
        settings.TemplateDescriptors.Single(s => s.Category == category).Descriptors.Select(d => d.ID.Value).ToList();

    [Theory]
    [InlineData(true, "1.0.7.0", true)]    // fresh install
    [InlineData(false, "", true)]          // settings from before LastAppliedVersion existed
    [InlineData(false, "1.0.6.9", true)]   // updating from the last release without rule files
    [InlineData(false, "1.0.7.0", false)]  // already offered once: a deleted file stays deleted
    [InlineData(false, "2.0.0.0", false)]
    public void ShouldInstall_OnFreshInstallOrUpdateFromBefore107(bool firstRun, string lastApplied, bool expected)
    {
        SettingsIO_BodyTypeRules.ShouldInstallBundledRuleFiles(firstRun, lastApplied).Should().Be(expected);
    }

    [Fact]
    public void Install_CopiesTheFile_AndAddsItsDescriptorsWithoutTouchingExistingOnes()
    {
        var source = Write(Bundled, "CBBE 3BA.json", RuleFile("CBBE 3BA", ("Build", new[] { "Slight", "Athletic" }), ("Arms", new[] { "Small", "Thick" })));
        var settings = new Settings_OBody
        {
            TemplateDescriptors = new()
            {
                new BodyShapeDescriptorShell
                {
                    Category = "Build",
                    CategoryDescription = "the user's own",
                    Descriptors = new() { new BodyShapeDescriptor { ID = new() { Category = "Build", Value = "Slight" }, ValueDescription = "mine" } },
                },
            },
        };

        var installed = SettingsIO_BodyTypeRules.InstallBundledRuleFiles(Bundled, Rules, settings, null);

        installed.Should().ContainSingle();
        File.ReadAllBytes(installed[0]).Should().Equal(File.ReadAllBytes(source));
        Values(settings, "Build").Should().Equal("Slight", "Athletic");
        Values(settings, "Arms").Should().Equal("Small", "Thick");
        var build = settings.TemplateDescriptors.Single(s => s.Category == "Build");
        build.CategoryDescription.Should().Be("the user's own");
        build.Descriptors[0].ValueDescription.Should().Be("mine");
    }

    [Fact]
    public void Install_NeverOverwritesAFileOfTheSameName()
    {
        Write(Bundled, "CBBE 3BA.json", RuleFile("CBBE 3BA", ("Arms", new[] { "Small" })));
        var mine = Write(Rules, "CBBE 3BA.json", RuleFile("CBBE 3BA"));
        var before = File.ReadAllBytes(mine);
        var settings = new Settings_OBody { TemplateDescriptors = new() };

        SettingsIO_BodyTypeRules.InstallBundledRuleFiles(Bundled, Rules, settings, null).Should().BeEmpty();

        File.ReadAllBytes(mine).Should().Equal(before);
        settings.TemplateDescriptors.Should().BeEmpty();
    }

    [Fact]
    public void Install_SkipsABodyTypeThatAlreadyHasARuleFileUnderAnotherName()
    {
        Write(Bundled, "CBBE 3BA.json", RuleFile("CBBE 3BA"));
        Write(Rules, "My 3BA rules.json", RuleFile("CBBE 3BA"));

        SettingsIO_BodyTypeRules.InstallBundledRuleFiles(Bundled, Rules, new Settings_OBody(), null).Should().BeEmpty();

        Directory.GetFiles(Rules).Select(Path.GetFileName).Should().Equal("My 3BA rules.json");
    }

    [Fact]
    public void Install_StillInstallsOtherBodyTypes()
    {
        Write(Bundled, "CBBE 3BA.json", RuleFile("CBBE 3BA"));
        Write(Rules, "BHUNP.json", RuleFile("BHUNP"));

        var installed = SettingsIO_BodyTypeRules.InstallBundledRuleFiles(Bundled, Rules, new Settings_OBody(), null);

        installed.Select(Path.GetFileName).Should().Equal("CBBE 3BA.json");
        SettingsIO_BodyTypeRules.LoadRuleSets(Rules, null).Select(r => r.BodyTypeName).Should().BeEquivalentTo("BHUNP", "CBBE 3BA");
    }

    [Fact]
    public void ShippedCbbe3baFile_LoadsLintsCleanAndDefinesEveryDescriptorItUses()
    {
        var path = Path.Combine(ShippedDirectory, "CBBE 3BA.json");
        File.Exists(path).Should().BeTrue("the default rule file is copied to the build output");

        var ruleSet = SettingsIO_BodyTypeRules.LoadRuleSet(path, msg => throw new Exception(msg), null);

        ruleSet.Should().NotBeNull();
        ruleSet!.BodyTypeName.Should().Be("CBBE 3BA");
        BodyTypeRuleLinter.Lint(ruleSet).Where(f => f.Severity == BodyTypeRuleLinter.Severity.Error).Should().BeEmpty();
        var defined = ruleSet.DescriptorDefinitions.SelectMany(s => s.Descriptors.Select(d => (s.Category, d.ID.Value))).ToHashSet();
        ruleSet.CollectReferencedDescriptors().Should().BeSubsetOf(defined);
    }

    [Fact]
    public void FreshInstall_GetsEveryShippedDescriptorInTheShippedOrder()
    {
        var settings = new Settings_OBody(); // the built-in defaults a fresh install starts from

        SettingsIO_BodyTypeRules.InstallBundledRuleFiles(ShippedDirectory, Rules, settings, null).Should().ContainSingle();

        var shipped = SettingsIO_BodyTypeRules.LoadRuleSet(Path.Combine(ShippedDirectory, "CBBE 3BA.json"), null, null)!;
        foreach (var shell in shipped.DescriptorDefinitions)
        {
            Values(settings, shell.Category).Should().Equal(shell.Descriptors.Select(d => d.ID.Value), shell.Category);
        }
    }
}
