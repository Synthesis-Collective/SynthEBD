using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using SynthEBD;
using Xunit;
using static SynthEBD.BodyTypeRuleLinter;

namespace SynthEBD.Tests;

/// <summary>
/// <see cref="BodyTypeRuleLinter"/> (the CLI's <c>lint</c> verb). Each check gets a minimal file that trips it and,
/// where it matters, a near miss that must not: reads through ratios count, draft rules and switched-off routes
/// don't, and Left/Right are the NPC's own side (+X is the NPC's right).
/// </summary>
public class BodyTypeRuleLinterTests
{
    private static NamedKeyVertex Box(string name, float minX, float maxX) => new()
    {
        Name = name, ShapeName = "3BA", Strategy = KeyVertexStrategy.BoundingBox, BoxMinX = minX, BoxMaxX = maxX,
    };

    private static MeasurementDefinition Distance(string name, string a, string b, bool enabled = true) => new()
    {
        Name = name, Kind = MeasurementKind.PointDistance, VertexRefNames = new() { a, b }, Enabled = enabled,
    };

    private static MeasurementDefinition Ratio(string name, string num, string den) => new()
    {
        Name = name, Kind = MeasurementKind.MeasurementRatio, MeasurementRefNames = new() { num, den },
    };

    private static MeasurementCondition M(string name, MeasurementComparator cmp, float value) =>
        new() { Kind = MeasurementConditionKind.Measurement, MeasurementName = name, Comparator = cmp, Value = value };

    private static MeasurementRule Rule(string category, string value, params MeasurementCondition[][] routes) => new()
    {
        Descriptor = new BodyShapeDescriptor.LabelSignature { Category = category, Value = value },
        GroupsORlogic = routes.Select(r => new AndGatedMeasurementGroup { ConditionsANDlogic = r.ToList() }).ToList(),
    };

    /// <summary>Two hip key vertices (+X box named Right, -X box named Left), a hip width, a waist width, and a
    /// waist-to-hip ratio that one rule reads.</summary>
    private static BodyTypeRuleSet File(params MeasurementRule[] extraRules)
    {
        var profile = new BodyTypeProfile { BodyTypeName = "CBBE 3BA" };
        profile.KeyVertices.AddRange(new[]
        {
            Box("Hip Right", 5, 9), Box("Hip Left", -9, -5), Box("Waist Right", 3, 6), Box("Waist Left", -6, -3),
        });
        profile.Measurements.Add(Distance("Hip Width", "Hip Left", "Hip Right", enabled: false));
        profile.Measurements.Add(Distance("Waist Width", "Waist Left", "Waist Right"));
        profile.Measurements.Add(Ratio("Waist to Hip", "Waist Width", "Hip Width"));
        profile.Rules.Add(Rule("Shape", "Hourglass", new[] { M("Waist to Hip", MeasurementComparator.LessThan, 0.7f) }));
        profile.Rules.AddRange(extraRules);
        return new BodyTypeRuleSet { BodyTypeName = "CBBE 3BA", MeasurementProfile = profile };
    }

    private static List<string> Codes(BodyTypeRuleSet file, Context? context = null) =>
        Lint(file, context).Select(f => f.Code).ToList();

    [Fact]
    public void CleanFile_HasNoFindings()
    {
        // The disabled Hip Width is read through the enabled ratio, which is allowed: it is computed for the ratio.
        Lint(File()).Should().BeEmpty();
    }

    [Fact]
    public void UnreadItems_AreReported_ReadsThroughRatiosCount()
    {
        var file = File();
        var p = file.MeasurementProfile!;
        p.Measurements.Add(Distance("Spare", "Hip Left", "Waist Left"));
        p.Measurements.Add(Distance("Spare Off", "Hip Left", "Waist Left", enabled: false));
        p.KeyVertices.Add(Box("Navel", -0.1f, 0.1f));
        p.Regions.Add(new NamedRegion { Name = "Belly", ShapeName = "3BA", BoxMinX = -3, BoxMaxX = 3 });

        var findings = Lint(file);

        findings.Should().ContainSingle(f => f.Code == BodyTypeRuleLinter.Codes.UnreadEnabledMeasurement && f.Subject.Contains("\"Spare\""));
        findings.Should().ContainSingle(f => f.Code == BodyTypeRuleLinter.Codes.UnreadMeasurement && f.Subject.Contains("Spare Off"));
        findings.Should().ContainSingle(f => f.Code == BodyTypeRuleLinter.Codes.UnreadKeyVertex && f.Subject.Contains("Navel"));
        findings.Should().ContainSingle(f => f.Code == BodyTypeRuleLinter.Codes.UnreadRegion && f.Subject.Contains("Belly"));
        findings.Should().NotContain(f => f.Subject.Contains("Hip Width"));
    }

    [Fact]
    public void ReadsFromDraftsAndSwitchedOffRoutes_DoNotCount()
    {
        var file = File();
        var p = file.MeasurementProfile!;
        p.Measurements.Add(Distance("Draft Only", "Hip Left", "Waist Left"));
        var draft = Rule("Shape", "Pear", new[] { M("Draft Only", MeasurementComparator.GreaterThan, 1) });
        draft.IsDraft = true;
        p.Rules.Add(draft);

        var finding = Lint(file).Single(f => f.Subject.Contains("Draft Only"));
        finding.Code.Should().Be(BodyTypeRuleLinter.Codes.UnreadEnabledMeasurement);
        finding.Message.Should().Contain("Only draft rules");
    }

    [Fact]
    public void ConditionOnDisabledMeasurement_IsAnError()
    {
        var file = File(Rule("Hips", "Wide", new[] { M("Hip Width", MeasurementComparator.GreaterThan, 10) }));
        Lint(file).Should().ContainSingle(f => f.Code == BodyTypeRuleLinter.Codes.ConditionOnDisabledMeasurement && f.Severity == Severity.Error);
    }

    [Theory]
    [InlineData(MeasurementComparator.GreaterThan, 5f, MeasurementComparator.LessThan, 4f, true)]
    [InlineData(MeasurementComparator.GreaterThan, 5f, MeasurementComparator.LessThan, 5f, true)]
    [InlineData(MeasurementComparator.GreaterThanOrEqual, 5f, MeasurementComparator.LessThan, 5f, true)]
    [InlineData(MeasurementComparator.GreaterThanOrEqual, 5f, MeasurementComparator.LessThanOrEqual, 5f, false)]
    [InlineData(MeasurementComparator.GreaterThan, 4f, MeasurementComparator.LessThan, 5f, false)]
    public void ContradictoryBounds_MakeARouteImpossible(MeasurementComparator lo, float loValue, MeasurementComparator hi, float hiValue, bool impossible)
    {
        var file = File(Rule("Waist", "Mid", new[] { M("Waist Width", lo, loValue), M("Waist Width", hi, hiValue) }));
        Codes(file).Contains(BodyTypeRuleLinter.Codes.ImpossibleRoute).Should().Be(impossible);
    }

    [Fact]
    public void RepeatedAndImpliedConditions_AndRepeatedRoutes()
    {
        var route = new[]
        {
            M("Waist Width", MeasurementComparator.GreaterThan, 5),
            M("Waist Width", MeasurementComparator.GreaterThan, 5),   // repeat
            M("Waist Width", MeasurementComparator.GreaterThan, 3),   // implied by > 5
        };
        var file = File(Rule("Waist", "Wide", route, route.Reverse().ToArray()));

        var codes = Codes(file);
        codes.Count(c => c == BodyTypeRuleLinter.Codes.RepeatedCondition).Should().Be(2);
        codes.Count(c => c == BodyTypeRuleLinter.Codes.ImpliedCondition).Should().Be(2);
        codes.Should().ContainSingle(c => c == BodyTypeRuleLinter.Codes.RepeatedRoute);
    }

    [Fact]
    public void DanglingReferences_AreErrors()
    {
        var file = File(Rule("Waist", "Wide",
            new[] { M("Nope", MeasurementComparator.GreaterThan, 1) },
            new[] { new MeasurementCondition { Kind = MeasurementConditionKind.DescriptorRef, RefCategory = "Build", RefValue = "Heavy" } }));
        var p = file.MeasurementProfile!;
        p.Measurements.Add(Distance("Broken", "Hip Left", "Missing Vertex"));
        p.Measurements.Add(Ratio("Broken Ratio", "Waist Width", "Missing Measurement"));
        p.KeyVertices.Add(new NamedKeyVertex { Name = "In Region", Strategy = KeyVertexStrategy.Region, RegionRefName = "No Region" });

        var errors = Lint(file).Where(f => f.Severity == Severity.Error).Select(f => f.Code).ToList();
        errors.Should().Contain(new[]
        {
            BodyTypeRuleLinter.Codes.DanglingMeasurement, BodyTypeRuleLinter.Codes.DanglingDescriptor,
            BodyTypeRuleLinter.Codes.DanglingKeyVertex, BodyTypeRuleLinter.Codes.DanglingRegion,
        });
        errors.Count(c => c == BodyTypeRuleLinter.Codes.DanglingMeasurement).Should().Be(2);
    }

    [Fact]
    public void DescriptorRef_DefinedButNeverProduced_IsInfo()
    {
        var file = File(Rule("Waist", "Wide",
            new[] { new MeasurementCondition { Kind = MeasurementConditionKind.DescriptorRef, RefCategory = "Build", RefValue = "Heavy" } }));
        var context = new Context { CatalogDescriptors = new HashSet<(string, string)> { ("Build", "Heavy") } };

        Lint(file, context).Should().ContainSingle(f => f.Code == BodyTypeRuleLinter.Codes.DescriptorOnlyManual && f.Severity == Severity.Info);
    }

    [Fact]
    public void UnknownSlider_IsReportedOnlyWhenSlidersAreKnown()
    {
        var slider = new MeasurementCondition { Kind = MeasurementConditionKind.Slider, SliderName = "Hipz", Comparator = MeasurementComparator.GreaterThan, Value = 1 };
        var file = File(Rule("Hips", "Wide", new[] { slider }));

        Codes(file).Should().NotContain(BodyTypeRuleLinter.Codes.UnknownSlider);
        var context = new Context { KnownSliders = new HashSet<string>(System.StringComparer.OrdinalIgnoreCase) { "Hips" } };
        Codes(file, context).Should().ContainSingle(c => c == BodyTypeRuleLinter.Codes.UnknownSlider);
    }

    [Theory]
    [InlineData("Hip Left", -1)]
    [InlineData("L_Hip", -1)]
    [InlineData("HipRight", 1)]
    [InlineData("Hip R", 1)]
    [InlineData("Bright Spot", 0)]
    [InlineData("Navel", 0)]
    [InlineData("Left to Right Span", 0)]
    public void NamedSide_ReadsWords(string name, int side) => NamedSide(name).Should().Be(side);

    [Fact]
    public void SideContradiction_UsesNpcOwnSide()
    {
        var file = File();
        var p = file.MeasurementProfile!;
        // +X is the NPC's right, so a box at +X named Left is wrong; the measurement reading only it is too.
        p.KeyVertices.Add(Box("Knee Left", 4, 6));
        p.KeyVertices.Add(Box("Knee Right Inner", 1, 3));
        p.Measurements.Add(Distance("Left Knee Gap", "Knee Left", "Knee Right Inner"));
        p.Rules.Add(Rule("Thighs", "Gap", new[] { M("Left Knee Gap", MeasurementComparator.GreaterThan, 1) }));
        p.KeyVertices.Add(new NamedKeyVertex { Name = "Ankle Left", Strategy = KeyVertexStrategy.Explicit, VertexIndex = 3 });

        var findings = Lint(file);

        findings.Where(f => f.Code == BodyTypeRuleLinter.Codes.SideContradiction).Select(f => f.Subject)
            .Should().BeEquivalentTo("key vertex \"Knee Left\"", "measurement \"Left Knee Gap\"");
        findings.Should().ContainSingle(f => f.Code == BodyTypeRuleLinter.Codes.SideUnchecked && f.Message.Contains("Ankle Left"));
    }
}
