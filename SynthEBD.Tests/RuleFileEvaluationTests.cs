using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using SynthEBD;
using Xunit;

namespace SynthEBD.Tests;

/// <summary>
/// <see cref="RuleFileEvaluation"/> (the CLI's <c>evaluate</c> verb): every cached slice classified through the
/// real engine, slices whose preset is gone or was edited since measuring are skipped, Manual annotations are
/// ignored unless asked for, and comparisons group label changes by category old -> new. Also pins
/// <see cref="AutoAnnotationService.ReadCacheEntries"/>: values whose fingerprint drifted from the profile under
/// review drop out, so a redefined measurement makes its categories unevaluable instead of reusing old numbers.
/// </summary>
public class RuleFileEvaluationTests
{
    private const string BodyType = "CBBE 3BA";
    private const string Waist = "Waist Width";

    private static BodyTypeProfile Profile(float threshold = 10f, string? defaultValue = "Average")
    {
        var profile = new BodyTypeProfile { Id = "p1", Name = "Test", BodyTypeName = BodyType };
        profile.KeyVertices.Add(new NamedKeyVertex { Name = "Waist Left", ShapeName = "3BA", VertexIndex = 1 });
        profile.KeyVertices.Add(new NamedKeyVertex { Name = "Waist Right", ShapeName = "3BA", VertexIndex = 2 });
        profile.Measurements.Add(new MeasurementDefinition
        {
            Name = Waist, Kind = MeasurementKind.PointDistance, VertexRefNames = new() { "Waist Left", "Waist Right" },
        });
        profile.Rules.Add(Rule("Waist", "Wide", Cond(Waist, MeasurementComparator.GreaterThan, threshold)));
        if (defaultValue != null) profile.DefaultDescriptorValuesByCategory["Waist"] = defaultValue;
        return profile;
    }

    private static MeasurementCondition Cond(string name, MeasurementComparator cmp, float value) =>
        new() { Kind = MeasurementConditionKind.Measurement, MeasurementName = name, Comparator = cmp, Value = value };

    private static MeasurementRule Rule(string category, string value, params MeasurementCondition[] conditions) => new()
    {
        Descriptor = new BodyShapeDescriptor.LabelSignature { Category = category, Value = value },
        GroupsORlogic = new() { new AndGatedMeasurementGroup { ConditionsANDlogic = conditions.ToList() } },
    };

    private static BodySlideSetting Preset(string label, float slider = 50)
    {
        var preset = new BodySlideSetting { Label = label, SliderGroup = BodyType };
        preset.SliderValues["Waist"] = new BodySlideSlider { SliderName = "Waist", Small = slider, Big = slider };
        return preset;
    }

    private static AutoAnnotationService.SlotMeasurements Slot(BodySlideSetting preset, float? waist)
    {
        var slot = new AutoAnnotationService.SlotMeasurements { PresetSliderHash = MeasurementCacheStore.ComputePresetSliderHash(preset) };
        slot.Known.Add(Waist);
        if (waist.HasValue) slot.Values[Waist] = waist.Value;
        return slot;
    }

    private static Func<string, Gender, BodySlideSetting?> Lookup(params BodySlideSetting[] presets) =>
        (label, _) => presets.FirstOrDefault(p => p.Label == label);

    [Fact]
    public void ClassifiesEverySlice_RuleMatchOrCategoryDefault()
    {
        var wide = Preset("Wide One");
        var narrow = Preset("Narrow One");
        var cache = new Dictionary<(string, Gender, int), AutoAnnotationService.SlotMeasurements>
        {
            [("Wide One", Gender.Female, 0)] = Slot(wide, 12),
            [("Narrow One", Gender.Female, 0)] = Slot(narrow, 8),
        };

        var result = RuleFileEvaluation.Evaluate(Profile(), cache, Lookup(wide, narrow));

        result.Skipped.Should().BeEmpty();
        result.Slices.Single(s => s.PresetLabel == "Wide One").Labels["Waist"].Should().Equal("Wide");
        result.Slices.Single(s => s.PresetLabel == "Narrow One").Labels["Waist"].Should().Equal("Average");
    }

    [Fact]
    public void SkipsSlicesWhosePresetIsMissingOrWasEdited()
    {
        var edited = Preset("Edited");
        var slot = Slot(edited, 12);
        edited.SliderValues["Waist"].Big = 90; // edited after it was measured
        var cache = new Dictionary<(string, Gender, int), AutoAnnotationService.SlotMeasurements>
        {
            [("Edited", Gender.Female, 0)] = slot,
            [("Gone", Gender.Female, 0)] = Slot(Preset("Gone"), 12),
        };

        var result = RuleFileEvaluation.Evaluate(Profile(), cache, Lookup(edited));

        result.Slices.Should().BeEmpty();
        result.Skipped.Select(s => (s.PresetLabel, s.Reason)).Should().BeEquivalentTo(new[]
        {
            ("Edited", RuleFileEvaluation.ReasonSlidersChanged),
            ("Gone", RuleFileEvaluation.ReasonPresetMissing),
        });
    }

    [Fact]
    public void ManualAnnotations_IgnoredByDefault_RespectedOnRequest()
    {
        var preset = Preset("Annotated");
        preset.BodyShapeDescriptorsByWeight = new()
        {
            [0] = new HashSet<AnnotatedDescriptorSignature>
            {
                new(new BodyShapeDescriptor.LabelSignature { Category = "Waist", Value = "Slim" }, BodyShapeAnnotationSource.Manual),
            },
        };
        var cache = new Dictionary<(string, Gender, int), AutoAnnotationService.SlotMeasurements>
        {
            [("Annotated", Gender.Female, 0)] = Slot(preset, 12),
        };

        RuleFileEvaluation.Evaluate(Profile(), cache, Lookup(preset)).Slices.Single().Labels["Waist"].Should().Equal("Wide");
        // The user owns the category: nothing automatic is assigned to it.
        RuleFileEvaluation.Evaluate(Profile(), cache, Lookup(preset), respectManual: true).Slices.Single().Labels
            .Should().NotContainKey("Waist");
    }

    [Fact]
    public void CategoryWithUncachedMeasurement_IsUnevaluable_AndGetsNoDefault()
    {
        var preset = Preset("Unmeasured");
        var cache = new Dictionary<(string, Gender, int), AutoAnnotationService.SlotMeasurements>
        {
            [("Unmeasured", Gender.Female, 0)] = new() { PresetSliderHash = MeasurementCacheStore.ComputePresetSliderHash(preset) },
        };

        var slice = RuleFileEvaluation.Evaluate(Profile(), cache, Lookup(preset)).Slices.Single();

        slice.Labels.Should().NotContainKey("Waist");
        slice.UnevaluableCategories.Should().Equal("Waist");
    }

    [Fact]
    public void Compare_GroupsChangesByCategoryOldToNew()
    {
        var a = Preset("A");
        var b = Preset("B");
        var c = Preset("C");
        var cache = new Dictionary<(string, Gender, int), AutoAnnotationService.SlotMeasurements>
        {
            [("A", Gender.Female, 0)] = Slot(a, 11),
            [("B", Gender.Female, 0)] = Slot(b, 11.5f),
            [("C", Gender.Female, 0)] = Slot(c, 20),
        };
        var lookup = Lookup(a, b, c);

        var baseline = RuleFileEvaluation.Evaluate(Profile(threshold: 10), cache, lookup);
        var candidate = RuleFileEvaluation.Evaluate(Profile(threshold: 12), cache, lookup);
        var comparison = RuleFileEvaluation.Compare(candidate, baseline);

        comparison.ComparedSlices.Should().Be(3);
        comparison.DifferingSlices.Should().Be(2);
        var change = comparison.Changes.Single();
        (change.Category, change.Old, change.New, change.Count).Should().Be(("Waist", "Wide", "Average", 2));

        RuleFileEvaluation.Compare(baseline, baseline).DifferingSlices.Should().Be(0);
    }

    [Fact]
    public void ReadCacheEntries_DropsValuesWhoseFingerprintDrifted()
    {
        var profile = Profile();
        var fps = MeasurementCacheStore.ComputeAllMeasurementFingerprints(profile.Measurements, profile.KeyVertices, profile.Regions);
        var data = new MeasurementCacheData { ProfileId = profile.Id };
        data.MeshSnapshots[BodyType] = new MeshSnapshot
        {
            Entries = new()
            {
                new CachedEntry
                {
                    PresetLabel = "A", Gender = Gender.Female, Weight = 0, PresetSliderHash = "h",
                    Measurements = new() { [Waist] = new CachedMeasurement { Value = 12, Fp = fps[Waist] } },
                },
            },
        };
        string path = Path.Combine(Path.GetTempPath(), "RuleFileEvaluationTests-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            MeasurementCacheStore.Save(data, path).Should().BeTrue();

            var same = AutoAnnotationService.ReadCacheEntries(path, profile, null);
            same[("A", Gender.Female, 0)].Values[Waist].Should().Be(12);

            var redefined = Profile();
            redefined.KeyVertices[0].VertexIndex = 99; // the measurement's key vertex moved
            var drifted = AutoAnnotationService.ReadCacheEntries(path, redefined, null);
            drifted[("A", Gender.Female, 0)].Known.Should().BeEmpty();
        }
        finally
        {
            File.Delete(path);
        }
    }
}
