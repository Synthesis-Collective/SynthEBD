using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using SynthEBD;
using Xunit;
using Vector3 = OpenTK.Mathematics.Vector3;
using static SynthEBD.RegionVolumeEvaluator;

namespace SynthEBD.Tests;

/// <summary>
/// <see cref="MeasurementKind.MidlineProfile"/>: the centre-line front contour seen from the side
/// (<see cref="MidlineProfileEvaluator"/>). The synthetic strip has one vertex per unit of height, Y 0..20 at X = 0,
/// flat at Z -5 except a triangular bulge between Y 1 and 9 that peaks at Z -8 on Y 5; the "back" is a dense column at
/// Z +10, and one arm vertex at X 20 sits further back still. Viewer space: the body faces -Z.
/// </summary>
public class MidlineProfileTests
{
    private const string Shape = "Body";
    private const int NavelIndex = 10; // the strip vertex at Y 10

    private static float FrontZ(int y) => y <= 1 || y >= 9 ? -5f : -5f - 3f * (1f - Math.Abs(y - 5) / 4f);

    private static (ResolvedRegion region, Vector3[] positions) Strip()
    {
        var pos = new List<Vector3>();
        for (int y = 0; y <= 20; y++) pos.Add(new Vector3(0, y, FrontZ(y)));
        int members = pos.Count;
        for (float y = 0; y <= 20; y += 0.25f) pos.Add(new Vector3(0, y, 10f)); // back column
        pos.Add(new Vector3(20, 5, 30f)); // an arm, outside the back column's |X| < 12
        var region = new ResolvedRegion
        {
            ShapeName = Shape,
            MemberVertexIndices = Enumerable.Range(0, members).ToArray(),
            MemberZeroedY = Enumerable.Range(0, members).Select(i => pos[i].Y).ToArray(),
        };
        return (region, pos.ToArray());
    }

    [Fact]
    public void Contour_RunsBottomToTop_WithPinnedEnds()
    {
        var (region, pos) = Strip();
        var c = MidlineProfileEvaluator.BuildContour(region, pos)!;
        c.Should().NotBeNull();
        c[0].Y.Should().BeApproximately(0.5f, 1e-5f, "the bottom point is the mean height of members within 1.5 of the bottom");
        c[^1].Y.Should().BeApproximately(19.5f, 1e-5f);
        c.Select(p => p.Y).Should().BeInAscendingOrder();
        c.Min(p => p.Z).Should().Be(-8f);
    }

    [Fact]
    public void LowerBellyBulge_IsTheForwardDistancePastTheMonsToNavelChord()
    {
        var (region, pos) = Strip();
        var c = MidlineProfileEvaluator.BuildContour(region, pos)!;
        MidlineProfileEvaluator.TryComputeLowerBellyBulge(c, navelY: 10f, out var v).Should().BeTrue();
        v.Should().BeApproximately(3f, 1e-5f, "the chord runs flat at Z -5 and the bulge peaks at Z -8");
    }

    [Fact]
    public void LowerBellyBulge_FlatStrip_IsZero()
    {
        var (region, pos) = Strip();
        for (int i = 0; i < region.MemberVertexIndices.Length; i++) pos[i] = new Vector3(0, pos[i].Y, -5f);
        var c = MidlineProfileEvaluator.BuildContour(region, pos)!;
        MidlineProfileEvaluator.TryComputeLowerBellyBulge(c, 10f, out var v).Should().BeTrue();
        v.Should().Be(0f);
    }

    [Fact]
    public void LowerBellyBulge_NavelBelowTheSecondPoint_Fails()
    {
        var (region, pos) = Strip();
        var c = MidlineProfileEvaluator.BuildContour(region, pos)!;
        MidlineProfileEvaluator.TryComputeLowerBellyBulge(c, navelY: 1f, out _).Should().BeFalse();
    }

    [Fact]
    public void BellyDepth_RunsFromTheMostForwardPointToTheBackOutline_IgnoringArms()
    {
        var (region, pos) = Strip();
        var c = MidlineProfileEvaluator.BuildContour(region, pos)!;
        MidlineProfileEvaluator.TryComputeBellyDepth(c, pos, out var v).Should().BeTrue();
        v.Should().BeApproximately(18f, 1e-5f, "back at Z +10, belly peak at Z -8; the arm at X 20 is outside the column");
    }

    [Fact]
    public void Contour_EmptyOrOutOfRangeRegion_IsNull()
    {
        var (region, pos) = Strip();
        MidlineProfileEvaluator.BuildContour(new ResolvedRegion { ShapeName = Shape }, pos).Should().BeNull();
        region.MemberVertexIndices[0] = pos.Length + 5;
        MidlineProfileEvaluator.BuildContour(region, pos).Should().BeNull();
    }

    // ---------- through the evaluator dispatch (region + navel key vertex) ----------

    private static bool Evaluate(MidlineProfileMetric metric, string navelRef, out float value, out BodySlideMeasurementEvaluator.MeasurementFailureReason reason)
    {
        var (region, pos) = Strip();
        var def = new MeasurementDefinition
        {
            Name = "m", Kind = MeasurementKind.MidlineProfile, RegionRefName = "Strip", ProfileMetric = metric,
            VertexRefNames = new List<string> { navelRef },
        };
        var kvs = new Dictionary<string, NamedKeyVertex>
        {
            ["Navel"] = new NamedKeyVertex { Name = "Navel", ShapeName = Shape, VertexIndex = NavelIndex },
        };
        return BodySlideMeasurementEvaluator.TryEvaluateMidlineProfile(def, kvs,
            (shape, idx) => shape == Shape && idx >= 0 && idx < pos.Length ? pos[idx] : null,
            shape => shape == Shape ? pos : null, null,
            new Dictionary<string, ResolvedRegion> { ["Strip"] = region },
            shape => shape == Shape ? pos : null, null, out value, out reason);
    }

    [Fact]
    public void Dispatch_ReadsTheNavelHeightForTheBulge()
    {
        Evaluate(MidlineProfileMetric.LowerBellyBulge, "Navel", out var v, out _).Should().BeTrue();
        v.Should().BeApproximately(3f, 1e-5f);
        Evaluate(MidlineProfileMetric.BellyDepth, "Navel", out var d, out _).Should().BeTrue();
        d.Should().BeApproximately(18f, 1e-5f);
    }

    [Fact]
    public void Dispatch_MissingNavel_FailsOnlyForTheBulge()
    {
        Evaluate(MidlineProfileMetric.LowerBellyBulge, "Nope", out _, out var reason).Should().BeFalse();
        reason.Should().Be(BodySlideMeasurementEvaluator.MeasurementFailureReason.MissingKeyVertex);
        Evaluate(MidlineProfileMetric.BellyDepth, "Nope", out _, out _).Should().BeTrue("depth reads no key vertex");
    }

    [Fact]
    public void BellyLead_IsHowFarTheMostForwardPointSitsInFrontOfTheReference()
    {
        var (region, pos) = Strip();
        var c = MidlineProfileEvaluator.BuildContour(region, pos)!;
        MidlineProfileEvaluator.TryComputeBellyLead(c, referenceZ: -6f, out var v).Should().BeTrue();
        v.Should().BeApproximately(2f, 1e-5f, "the belly peaks at Z -8, the reference sits at Z -6");
        MidlineProfileEvaluator.TryComputeBellyLead(c, referenceZ: -9f, out var behind).Should().BeTrue();
        behind.Should().BeApproximately(-1f, 1e-5f, "a reference in front of the belly gives a negative lead");
    }

    [Fact]
    public void Dispatch_BellyLead_ReadsRefAsTheReference()
    {
        Evaluate(MidlineProfileMetric.BellyLead, "Navel", out var v, out _).Should().BeTrue();
        v.Should().BeApproximately(3f, 1e-5f, "ref A (the Y 10 strip vertex) sits at Z -5, the belly peaks at Z -8");
        Evaluate(MidlineProfileMetric.BellyLead, "Nope", out _, out var reason).Should().BeFalse();
        reason.Should().Be(BodySlideMeasurementEvaluator.MeasurementFailureReason.MissingKeyVertex);
    }

    [Fact]
    public void BellySagitta_IsTheForwardDistancePastTheWholeStripChord()
    {
        var (region, pos) = Strip();
        var c = MidlineProfileEvaluator.BuildContour(region, pos)!;
        MidlineProfileEvaluator.TryComputeBellySagitta(c, out var v).Should().BeTrue();
        v.Should().BeApproximately(3f, 1e-5f, "both ends sit at Z -5 and the bulge peaks at Z -8");
    }

    [Fact]
    public void BellySagitta_TwoPointContour_Fails()
    {
        MidlineProfileEvaluator.TryComputeBellySagitta(new List<(float, float)> { (0f, -5f), (10f, -5f) }, out _).Should().BeFalse();
    }

    [Fact]
    public void BellyCrease_IsHowFarTheContourDipsBehindThePeakToTopChord()
    {
        var (region, pos) = Strip();
        var c = MidlineProfileEvaluator.BuildContour(region, pos)!;
        MidlineProfileEvaluator.TryComputeBellyCrease(c, out var v).Should().BeTrue();
        // interior points sit at half-unit heights (the bottom point is at Y 0.5), so the peak point is (5.5, -8) and the
        // top (19.5, -5); the deepest dip behind that chord is where the bulge ends, the point at 9.5 (Z -5), where the
        // chord is at -8 + 3 * 4 / 14
        v.Should().BeApproximately(3f * (1f - 4f / 14f), 1e-4f);
    }

    [Fact]
    public void BellyCrease_OneSmoothBulgeToTheTop_IsZero()
    {
        // the belly keeps coming forward all the way up: the most forward point is the top one, so there is no step
        var contour = Enumerable.Range(0, 10).Select(y => ((float)y, -5f - 0.3f * y)).ToList();
        MidlineProfileEvaluator.TryComputeBellyCrease(contour, out var v).Should().BeTrue();
        v.Should().Be(0f);
        // a straight run from the peak to the top sits on the chord: also no crease
        var straight = new List<(float, float)> { (0f, -5f), (2f, -8f), (4f, -7f), (6f, -6f), (8f, -5f) };
        MidlineProfileEvaluator.TryComputeBellyCrease(straight, out var s).Should().BeTrue();
        s.Should().BeApproximately(0f, 1e-5f);
    }

    [Fact]
    public void Dispatch_SagittaAndCrease_ReadNoKeyVertex()
    {
        Evaluate(MidlineProfileMetric.BellySagitta, "Nope", out var sag, out _).Should().BeTrue();
        sag.Should().BeApproximately(3f, 1e-5f);
        Evaluate(MidlineProfileMetric.BellyCrease, "Nope", out var crease, out _).Should().BeTrue();
        crease.Should().BeApproximately(3f * (1f - 4f / 14f), 1e-4f);
        MidlineProfileEvaluator.ReadsReferencePoint(MidlineProfileMetric.BellySagitta).Should().BeFalse();
        MidlineProfileEvaluator.ReadsReferencePoint(MidlineProfileMetric.BellyCrease).Should().BeFalse();
        MidlineProfileEvaluator.ReadsReferencePoint(MidlineProfileMetric.LowerBellyBulge).Should().BeTrue();
        MidlineProfileEvaluator.ReadsReferencePoint(MidlineProfileMetric.BellyLead).Should().BeTrue();
    }

    // ---------- signed lower-belly bulge ----------

    [Fact]
    public void LowerBellySignedBulge_ForwardBulge_MatchesTheBulge()
    {
        var (region, pos) = Strip();
        var c = MidlineProfileEvaluator.BuildContour(region, pos)!;
        MidlineProfileEvaluator.TryComputeLowerBellySignedBulge(c, navelY: 10f, out var v).Should().BeTrue();
        v.Should().BeApproximately(3f, 1e-5f, "the front comes forward 3 past the chord and never falls behind it");
    }

    [Fact]
    public void LowerBellySignedBulge_CavedInFront_IsNegative_WhileTheBulgeIsZero()
    {
        var (region, pos) = Strip();
        for (int y = 0; y <= 20; y++) pos[y] = new Vector3(0, y, -10f - FrontZ(y)); // mirror the bulge about Z -5: a hollow
        var c = MidlineProfileEvaluator.BuildContour(region, pos)!;
        MidlineProfileEvaluator.TryComputeLowerBellySignedBulge(c, 10f, out var signed).Should().BeTrue();
        signed.Should().BeApproximately(-3f, 1e-5f, "the front falls 3 behind the mons-to-navel chord");
        MidlineProfileEvaluator.TryComputeLowerBellyBulge(c, 10f, out var bulge).Should().BeTrue();
        bulge.Should().Be(0f, "the unsigned bulge cannot go below zero");
    }

    [Fact]
    public void LowerBellySignedBulge_TakesTheLargerDeviation()
    {
        // chord from (0, -5) to (8, -5): 1 forward at Y 2, 2 behind at Y 6
        var contour = new List<(float, float)> { (0f, -5f), (2f, -6f), (4f, -5f), (6f, -3f), (8f, -5f), (12f, -5f) };
        MidlineProfileEvaluator.TryComputeLowerBellySignedBulge(contour, navelY: 8f, out var v).Should().BeTrue();
        v.Should().BeApproximately(-2f, 1e-5f);
        var tie = new List<(float, float)> { (0f, -5f), (2f, -7f), (4f, -5f), (6f, -3f), (8f, -5f) };
        MidlineProfileEvaluator.TryComputeLowerBellySignedBulge(tie, 8f, out var t).Should().BeTrue();
        t.Should().BeApproximately(2f, 1e-5f, "a tie reads as forward");
    }

    [Fact]
    public void LowerBellySignedBulge_FlatStrip_IsZero_AndALowNavelFails()
    {
        var (region, pos) = Strip();
        var c = MidlineProfileEvaluator.BuildContour(region, pos)!;
        MidlineProfileEvaluator.TryComputeLowerBellySignedBulge(c, navelY: 1f, out _).Should().BeFalse();
        for (int i = 0; i < region.MemberVertexIndices.Length; i++) pos[i] = new Vector3(0, pos[i].Y, -5f);
        c = MidlineProfileEvaluator.BuildContour(region, pos)!;
        MidlineProfileEvaluator.TryComputeLowerBellySignedBulge(c, 10f, out var v).Should().BeTrue();
        v.Should().Be(0f);
    }

    [Fact]
    public void Dispatch_SignedBulge_ReadsTheNavel()
    {
        MidlineProfileEvaluator.ReadsReferencePoint(MidlineProfileMetric.LowerBellySignedBulge).Should().BeTrue();
        Evaluate(MidlineProfileMetric.LowerBellySignedBulge, "Navel", out var v, out _).Should().BeTrue();
        v.Should().BeApproximately(3f, 1e-5f);
        Evaluate(MidlineProfileMetric.LowerBellySignedBulge, "Nope", out _, out var reason).Should().BeFalse();
        reason.Should().Be(BodySlideMeasurementEvaluator.MeasurementFailureReason.MissingKeyVertex);
    }

    // ---------- model helpers, fingerprint, editor row ----------

    [Fact]
    public void ModelHelpers_TreatMidlineProfileAsARegionKindWithOneRef()
    {
        MeasurementMath.ReadsRegion(MeasurementKind.MidlineProfile).Should().BeTrue();
        MeasurementMath.VertexRefCount(MeasurementKind.MidlineProfile).Should().Be(1);
    }

    [Fact]
    public void Fingerprint_CoversMetricAndNavel_AndLeavesOtherKindsUnchanged()
    {
        var regions = new Dictionary<string, NamedRegion> { ["Strip"] = new NamedRegion { Name = "Strip", ShapeName = Shape } };
        var kvs = new Dictionary<string, NamedKeyVertex>
        {
            ["A"] = new NamedKeyVertex { Name = "A", ShapeName = Shape, VertexIndex = 1 },
            ["B"] = new NamedKeyVertex { Name = "B", ShapeName = Shape, VertexIndex = 2 },
        };
        string Fp(MeasurementDefinition d) => MeasurementCacheStore.ComputeMeasurementFingerprint(d, kvs, regions, null);
        MeasurementDefinition Mp(MidlineProfileMetric m, string navel) => new()
        {
            Name = "m", Kind = MeasurementKind.MidlineProfile, RegionRefName = "Strip", ProfileMetric = m,
            VertexRefNames = new List<string> { navel },
        };

        Fp(Mp(MidlineProfileMetric.LowerBellyBulge, "A")).Should().NotBe(Fp(Mp(MidlineProfileMetric.BellyDepth, "A")));
        Fp(Mp(MidlineProfileMetric.LowerBellyBulge, "A")).Should().NotBe(Fp(Mp(MidlineProfileMetric.LowerBellyBulge, "B")));
        Fp(Mp(MidlineProfileMetric.BellyDepth, "A")).Should().Be(Fp(Mp(MidlineProfileMetric.BellyDepth, "B")),
            "belly depth reads no key vertex");
        Fp(Mp(MidlineProfileMetric.BellyLead, "A")).Should().NotBe(Fp(Mp(MidlineProfileMetric.BellyLead, "B")),
            "belly lead reads its reference point");
        Fp(Mp(MidlineProfileMetric.BellyLead, "A")).Should().NotBe(Fp(Mp(MidlineProfileMetric.LowerBellyBulge, "A")));
        Fp(Mp(MidlineProfileMetric.BellySagitta, "A")).Should().Be(Fp(Mp(MidlineProfileMetric.BellySagitta, "B")),
            "the whole-belly bulge reads no key vertex");
        Fp(Mp(MidlineProfileMetric.BellyCrease, "A")).Should().Be(Fp(Mp(MidlineProfileMetric.BellyCrease, "B")));
        Fp(Mp(MidlineProfileMetric.BellySagitta, "A")).Should().NotBe(Fp(Mp(MidlineProfileMetric.BellyCrease, "A")));

        var girth = new MeasurementDefinition { Name = "g", Kind = MeasurementKind.Girth, RegionRefName = "Strip" };
        var girthEdited = new MeasurementDefinition { Name = "g", Kind = MeasurementKind.Girth, RegionRefName = "Strip", ProfileMetric = MidlineProfileMetric.BellyDepth };
        Fp(girth).Should().Be(Fp(girthEdited));
    }

    [Fact]
    public void EditorRow_RoundTripsMetricRegionAndOnlyTheNavelRef()
    {
        var src = new MeasurementDefinition
        {
            Name = "belly_depth", Kind = MeasurementKind.MidlineProfile, RegionRefName = "Belly Midline",
            ProfileMetric = MidlineProfileMetric.BellyDepth, VertexRefNames = new List<string> { "NavelFront", "Stale" },
        };
        var row = new VM_MeasurementDefinition(src, null!);
        row.ShowProfileMetricField.Should().BeTrue();
        row.ShowDistanceAxisPicker.Should().BeFalse();
        row.ShowVertexRefFields.Should().BeTrue();
        var dumped = row.DumpToModel();
        dumped.Kind.Should().Be(MeasurementKind.MidlineProfile);
        dumped.ProfileMetric.Should().Be(MidlineProfileMetric.BellyDepth);
        dumped.RegionRefName.Should().Be("Belly Midline");
        dumped.VertexRefNames.Should().Equal("NavelFront");
    }
}
