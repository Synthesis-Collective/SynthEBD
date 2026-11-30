using System.Collections.Generic;
using FluentAssertions;
using Xunit;

namespace SynthEBD.Tests;

/// <summary>
/// Unit tests for the slider-only <see cref="BodySlideGroupClassifier"/>. Each test builds a
/// minimal in-memory registry, marks entries installed, and asserts that
/// <see cref="BodySlideGroupClassifier.Classify"/> resolves the preset deterministically from
/// slider names alone.
/// </summary>
public class BodySlideGroupClassifierTests
{
    private static BodyTypeRegistryEntry MakeEntry(string name, Gender gender, bool installed, params string[] sliders)
    {
        var entry = new BodyTypeRegistryEntry
        {
            Name = name,
            Gender = gender,
            IsInstalled = installed,
        };
        foreach (var s in sliders) entry.ResolvedSliders.Add(s);
        return entry;
    }

    [Fact]
    public void NoCatalogs_ReturnsUnknown()
    {
        // Neither installed nor fallback-seeded: entry has no ResolvedSliders, so the classifier
        // has nothing to match against and the "no-installed-bodies" branch fires.
        var classifier = new BodySlideGroupClassifier();
        classifier.SetRegistry(new List<BodyTypeRegistryEntry>
        {
            MakeEntry("CBBE", Gender.Female, installed: false /* no sliders below */),
        });

        var result = classifier.Classify("AnyPreset", new[] { "Waist" });

        result.BodyType.Should().Be("Unknown");
        result.Reason.Should().Be("no-installed-bodies");
    }

    [Fact]
    public void EmptyPresetSliders_ReturnsUnknown()
    {
        var classifier = new BodySlideGroupClassifier();
        classifier.SetRegistry(new List<BodyTypeRegistryEntry>
        {
            MakeEntry("CBBE", Gender.Female, installed: true, "Waist"),
        });

        var result = classifier.Classify("AnyPreset", new string[] { });

        result.BodyType.Should().Be("Unknown");
        result.Reason.Should().Be("preset-has-no-sliders");
    }

    [Fact]
    public void SingleMatch_ReturnsThatBody()
    {
        var classifier = new BodySlideGroupClassifier();
        classifier.SetRegistry(new List<BodyTypeRegistryEntry>
        {
            MakeEntry("CBBE", Gender.Female, installed: true, "Waist", "Hips"),
            MakeEntry("HIMBO", Gender.Male, installed: true, "Chest", "Arms"),
        });

        var result = classifier.Classify("CBBEPreset", new[] { "Waist", "Hips" });

        result.BodyType.Should().Be("CBBE");
        result.Gender.Should().Be(Gender.Female);
        result.Reason.Should().Be("exact-match");
    }

    [Fact]
    public void NoSubsetMatch_ReturnsUnknownWithFemaleByDefault()
    {
        var classifier = new BodySlideGroupClassifier();
        classifier.SetRegistry(new List<BodyTypeRegistryEntry>
        {
            MakeEntry("CBBE", Gender.Female, installed: true, "Waist", "Hips"),
        });

        // AlienSlider is in no catalog -- the non-body-slider filter drops it before
        // coverage math, leaving zero sliders to classify. Returns Unknown with a distinct
        // reason so callers can tell "preset had no recognizable body sliders at all"
        // from "preset had body sliders that no catalog covered above threshold".
        var result = classifier.Classify("Mystery", new[] { "AlienSlider" });

        result.BodyType.Should().Be("Unknown");
        result.Reason.Should().Be("no-body-sliders-in-preset");
        result.Gender.Should().Be(Gender.Female);
    }

    [Fact]
    public void NonBodySlidersAreDroppedBeforeCoverage()
    {
        // Regression guard for "CBBE Vanilla Plus"-style presets: BodySlide XMLs routinely
        // carry a single <Preset> with SetSliders for the body *and* outfits (cape, cloak,
        // fur skirt). Those outfit sliders never appear in any body catalog. Without pre-
        // filtering they get counted as "missing" against every body, pushing coverage
        // below threshold and returning Unknown for presets that are obviously CBBE.
        // After the filter, only body sliders count toward coverage.
        var classifier = new BodySlideGroupClassifier();
        classifier.SetRegistry(new List<BodyTypeRegistryEntry>
        {
            MakeEntry("CBBE", Gender.Female, installed: true, "Waist", "Hips", "Breasts"),
        });

        var result = classifier.Classify("CBBE-Plus-Outfits",
            new[] { "Waist", "Hips", "Breasts", "Cape", "Cloak", "Fur skirt", "HB" });

        result.BodyType.Should().Be("CBBE");
        result.Reason.Should().Be("exact-match");
    }

    [Fact]
    public void PresetWithSingleKnownMaleSliderClassifiesAsMaleBody()
    {
        // Prior behavior (before the non-body filter) returned Unknown+Male for a preset
        // that mixed one HIMBO-known slider with one unknown: below threshold on the raw
        // 2-slider count. With filtering, the unknown slider is dropped as non-body and
        // the remaining Chest exact-matches HIMBO. Treating a 1-slider exact match as a
        // confident HIMBO classification is correct: the "unknown" slider was never
        // evidence against a body, only noise from an outfit-polluted preset.
        var classifier = new BodySlideGroupClassifier();
        classifier.SetRegistry(new List<BodyTypeRegistryEntry>
        {
            MakeEntry("CBBE", Gender.Female, installed: true, "Waist"),
            MakeEntry("HIMBO", Gender.Male, installed: true, "Chest", "Arms"),
        });

        var result = classifier.Classify("Junk", new[] { "Chest", "Mystery" });

        result.BodyType.Should().Be("HIMBO");
        result.Gender.Should().Be(Gender.Male);
    }

    [Fact]
    public void MultipleMatches_PicksMostGeneral()
    {
        // CBBE 3BA's catalog is a superset of CBBE's. A preset using only CBBE-known sliders
        // matches both -- we should pick CBBE (the smaller / more general catalog).
        var cbbe = MakeEntry("CBBE", Gender.Female, installed: true, "Waist", "Hips");
        var threeBa = MakeEntry("CBBE 3BA", Gender.Female, installed: true,
            "Waist", "Hips", "Breast", "Belly");
        var classifier = new BodySlideGroupClassifier();
        classifier.SetRegistry(new List<BodyTypeRegistryEntry> { cbbe, threeBa });

        var result = classifier.Classify("Ambiguous", new[] { "Waist", "Hips" });

        result.BodyType.Should().Be("CBBE");
        result.Reason.Should().Contain("most-general");
    }

    [Fact]
    public void PresetUsingSupersetExclusiveSlider_ResolvesToSuperset()
    {
        // Same registry as above, but the preset uses "Belly" -- which only CBBE 3BA carries.
        // CBBE drops out of the candidate set; only CBBE 3BA matches.
        var cbbe = MakeEntry("CBBE", Gender.Female, installed: true, "Waist", "Hips");
        var threeBa = MakeEntry("CBBE 3BA", Gender.Female, installed: true,
            "Waist", "Hips", "Breast", "Belly");
        var classifier = new BodySlideGroupClassifier();
        classifier.SetRegistry(new List<BodyTypeRegistryEntry> { cbbe, threeBa });

        var result = classifier.Classify("BellyPreset", new[] { "Waist", "Hips", "Belly" });

        result.BodyType.Should().Be("CBBE 3BA");
        result.Reason.Should().Be("exact-match");
    }

    [Fact]
    public void DriftPreset_ResolvesToClosestNearMatch()
    {
        // Simulates the Alera case: the preset uses 20 sliders (10 CBBE-common + 10 3BA-exclusive),
        // but 3BA's reference OSD drops 1 legacy slider the preset still sets. 3BA coverage =
        // 19/20 = 95 % (above 75 %), so it must still resolve to 3BA -- with a "closest-match" reason.
        var cbbe = MakeEntry("CBBE", Gender.Female, installed: true,
            "Waist", "Hips", "Breast", "Butt", "Thighs", "Calves", "Arms", "Shoulders", "Neck", "AreolaSize");
        var threeBa = MakeEntry("CBBE 3BA", Gender.Female, installed: true,
            "Waist", "Hips", "Breast", "Butt", "Thighs", "Calves", "Arms", "Shoulders", "Neck",
            // no AreolaSize -- drift slider
            "BellyBig", "BreastCollision", "NippleErect", "BreastSide", "ButtUnderFold",
            "ThighCurves", "Pushup", "3BA_Underbust", "3BA_Ribcage", "3BA_Sternum");
        var classifier = new BodySlideGroupClassifier();
        classifier.SetRegistry(new List<BodyTypeRegistryEntry> { cbbe, threeBa });

        // Preset: 10 CBBE-common + 10 3BA-exclusive. 3BA misses only "AreolaSize".
        // CBBE coverage = 10/20 = 50 % -- below threshold, dropped.
        var presetSliders = new[]
        {
            "Waist", "Hips", "Breast", "Butt", "Thighs", "Calves", "Arms", "Shoulders", "Neck", "AreolaSize",
            "BellyBig", "BreastCollision", "NippleErect", "BreastSide", "ButtUnderFold",
            "ThighCurves", "Pushup", "3BA_Underbust", "3BA_Ribcage", "3BA_Sternum",
        };
        var result = classifier.Classify("Alera-like", presetSliders);

        result.BodyType.Should().Be("CBBE 3BA");
        result.Reason.Should().Be("closest-match-1-drift");
    }

    [Fact]
    public void UninstalledEntry_WithFallbackSliders_Classifies()
    {
        // BHUNP isn't installed but its shipped catalog was loaded as fallback, giving it
        // non-empty ResolvedSliders. A preset that only BHUNP covers should still resolve.
        var classifier = new BodySlideGroupClassifier();
        classifier.SetRegistry(new List<BodyTypeRegistryEntry>
        {
            MakeEntry("CBBE", Gender.Female, installed: true, "Waist", "Hips"),
            MakeEntry("BHUNP", Gender.Female, installed: false, "BHUNP_Butt", "BHUNP_Breast", "BHUNP_Thigh"),
        });

        var result = classifier.Classify("BHUNP-Preset", new[] { "BHUNP_Butt", "BHUNP_Breast", "BHUNP_Thigh" });

        result.BodyType.Should().Be("BHUNP");
        result.Reason.Should().Be("exact-match");
    }

    [Fact]
    public void InstalledBeatsUninstalled_OnCoverageTie()
    {
        // Both CBBE (uninstalled/fallback) and BHUNP (installed) cover the preset 100 %. Since
        // BHUNP has the larger native catalog, the smaller-native tiebreak would otherwise prefer
        // CBBE -- but installed-wins takes priority and BHUNP should be picked.
        var classifier = new BodySlideGroupClassifier();
        classifier.SetRegistry(new List<BodyTypeRegistryEntry>
        {
            MakeEntry("CBBE", Gender.Female, installed: false, "Waist", "Hips"),
            MakeEntry("BHUNP", Gender.Female, installed: true, "Waist", "Hips", "Thigh"),
        });

        var result = classifier.Classify("Test", new[] { "Waist", "Hips" });

        result.BodyType.Should().Be("BHUNP");
    }

    [Fact]
    public void SetRegistry_NullRegistry_DoesNotThrow()
    {
        var classifier = new BodySlideGroupClassifier();
        classifier.SetRegistry(null!);

        classifier.HasCatalogs.Should().BeFalse();
        var result = classifier.Classify("X", new[] { "Y" });
        result.BodyType.Should().Be("Unknown");
    }
    [Fact]
    public void TiedBodies_AreAllCompatible_MainPickFirst()
    {
        // The BHUNP case: a preset using only sliders BHUNP, COCO and Unified UNP all carry fits each of them
        // perfectly. The main pick stays the smallest catalog (COCO); all three are compatible.
        var classifier = new BodySlideGroupClassifier();
        classifier.SetRegistry(new List<BodyTypeRegistryEntry>
        {
            MakeEntry("Unified UNP", Gender.Female, installed: false, "Breasts", "Butt", "Waist", "Hips", "Thighs"),
            MakeEntry("BHUNP", Gender.Female, installed: false, "Breasts", "Butt", "Waist", "Hips"),
            MakeEntry("COCO Body", Gender.Female, installed: false, "Breasts", "Butt", "Waist"),
            MakeEntry("CBBE", Gender.Female, installed: false, "Breasts", "Butt", "Belly"),
        });

        var result = classifier.Classify("BHUNP - 7B Original", new[] { "Breasts", "Butt", "Waist" });

        result.BodyType.Should().Be("COCO Body");
        result.CompatibleBodyTypes.Should().Equal("COCO Body", "BHUNP", "Unified UNP");
    }

    [Fact]
    public void BodyMissingMoreSliders_IsNotCompatible()
    {
        // CBBE covers 3 of 4 sliders (75%, a candidate) but misses one that 3BA has: only 3BA fits.
        var classifier = new BodySlideGroupClassifier();
        classifier.SetRegistry(new List<BodyTypeRegistryEntry>
        {
            MakeEntry("CBBE", Gender.Female, installed: true, "Breasts", "Butt", "Waist"),
            MakeEntry("CBBE 3BA", Gender.Female, installed: true, "Breasts", "Butt", "Waist", "ButtShape2"),
        });

        var result = classifier.Classify("3BA preset", new[] { "Breasts", "Butt", "Waist", "ButtShape2" });

        result.BodyType.Should().Be("CBBE 3BA");
        result.CompatibleBodyTypes.Should().Equal("CBBE 3BA");
    }

    [Fact]
    public void OtherGender_IsNeverCompatible()
    {
        var classifier = new BodySlideGroupClassifier();
        classifier.SetRegistry(new List<BodyTypeRegistryEntry>
        {
            MakeEntry("CBBE", Gender.Female, installed: true, "Arms", "Legs"),
            MakeEntry("HIMBO", Gender.Male, installed: true, "Arms", "Legs", "Chest"),
        });

        var result = classifier.Classify("Shared names", new[] { "Arms", "Legs" });

        result.BodyType.Should().Be("CBBE");
        result.CompatibleBodyTypes.Should().Equal("CBBE");
    }

    [Fact]
    public void Unknown_HasNoCompatibleBodies()
    {
        var classifier = new BodySlideGroupClassifier();
        classifier.SetRegistry(new List<BodyTypeRegistryEntry>
        {
            MakeEntry("CBBE", Gender.Female, installed: true, "Waist"),
            MakeEntry("HIMBO", Gender.Male, installed: true, "Chest"),
        });

        // Each body covers only half the preset's sliders: below the coverage threshold for both.
        var result = classifier.Classify("Half and half", new[] { "Waist", "Chest" });

        result.BodyType.Should().Be("Unknown");
        result.CompatibleBodyTypes.Should().BeEmpty();
    }

    [Fact]
    public void FitsBodyType_And_AsBodyType_FollowCompatibleBodies()
    {
        var preset = new BodySlideSetting { Label = "P", SliderGroup = "COCO Body", CompatibleBodyTypes = new() { "COCO Body", "BHUNP" } };

        preset.FitsBodyType("bhunp").Should().BeTrue();
        preset.FitsBodyType("CBBE").Should().BeFalse();
        preset.GetAllBodyTypes().Should().Equal("COCO Body", "BHUNP");
        preset.AsBodyType("BHUNP").SliderGroup.Should().Be("BHUNP");
        preset.AsBodyType("BHUNP").SliderValues.Should().BeSameAs(preset.SliderValues);
        preset.AsBodyType("CBBE").Should().BeSameAs(preset);
        preset.SliderGroup.Should().Be("COCO Body");
    }
}
