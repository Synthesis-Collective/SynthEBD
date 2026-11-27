using System;
using System.Collections.Generic;
using Vector3 = OpenTK.Mathematics.Vector3;

namespace SynthEBD;

/// <summary>
/// Pure geometry core for the <c>MidlineProfile</c> body measurement: the front contour along the body's centre
/// line, seen from the side, which is how the Annotation Panel's side view shows a belly.
///
/// The strip is a <see cref="NamedRegion"/> (a thin box around X = 0 over the front skin, mons to sternum base), but
/// only its member vertices are read, selected on the sliders-0 mesh by <see cref="RegionVolumeEvaluator.ResolveRegion"/>.
/// So the same skin is read on every preset, however the sliders move it: a min-Z trace of the plain centre line
/// would follow the cleavage instead once a bust closes over it.
///
/// Viewer space: Y up, the body faces -Z, so "forward" is more negative Z. The contour is built bottom to top:
///   bottom point  the strip's lowest members (zeroed Y within <see cref="EndBand"/> of the strip's bottom): mean
///                 deformed Y, most forward deformed Z
///   top point     the same for the strip's highest members
///   interior      one point per <see cref="BinStep"/> of deformed height above the bottom point: the most forward
///                 member within half a step of that height (heights with no member are skipped)
/// <see cref="MidlineProfileMetric.LowerBellyBulge"/> = how far the contour comes forward past the chord between its
/// first and last points at or below the navel's deformed height. <see cref="MidlineProfileMetric.BellyDepth"/> =
/// from the contour's most forward point back to the back outline (the most rearward vertex of the whole shape with
/// |X| &lt; <see cref="BackHalfWidth"/> within half a step of that height). <see cref="MidlineProfileMetric.BellyLead"/> =
/// how far that most forward point sits in front of a reference point (a key vertex such as the upper sternum).
/// <see cref="MidlineProfileMetric.BellySagitta"/> = how far the contour comes forward past the chord between its first
/// and last points (the whole belly). <see cref="MidlineProfileMetric.BellyCrease"/> = how far the contour dips back
/// behind the chord from its most forward point to its last point (the step above a lower-belly pad).
/// <see cref="MidlineProfileMetric.LowerBellySignedBulge"/> = the lower-belly bulge with its sign kept: negative when
/// the front caves in behind the mons-to-navel chord further than it comes forward past it.
///
/// Mirrors the offline <c>obody_arm_tools/belly_trace.py</c>, which validated both metrics against the user's
/// BellyShape reads. No application dependencies, so it is unit-testable in isolation.
/// </summary>
public static class MidlineProfileEvaluator
{
    /// <summary>Bump when the algorithm changes; it is part of the measurement-cache fingerprint, so cached values
    /// are re-measured.</summary>
    public const int AlgorithmVersion = 1; // BellyLead, BellySagitta and BellyCrease (added later) reuse the contour unchanged

    /// <summary>Zeroed-space height band (raw units) at each end of the strip whose members form the end points.</summary>
    public const float EndBand = 1.5f;

    /// <summary>Deformed-height spacing (raw units) of the contour's interior points.</summary>
    public const float BinStep = 1.0f;

    /// <summary>Half-width (raw units) of the torso column searched for the back outline; wide enough for the whole
    /// back, narrow enough to leave out the arms.</summary>
    public const float BackHalfWidth = 12f;

    /// <summary>The centre-line front contour, bottom to top, as (deformed Y, deformed Z) points. Null when the region
    /// has no members, a member index is out of range, or fewer than two points result.</summary>
    public static List<(float Y, float Z)>? BuildContour(RegionVolumeEvaluator.ResolvedRegion region, Vector3[] positions)
    {
        if (region == null || positions == null) return null;
        var members = region.MemberVertexIndices;
        var zys = region.MemberZeroedY;
        if (members == null || zys == null || members.Length == 0 || zys.Length != members.Length) return null;
        foreach (var vid in members)
            if ((uint)vid >= (uint)positions.Length) return null;

        float minZY = float.MaxValue, maxZY = float.MinValue;
        foreach (var y in zys) { if (y < minZY) minZY = y; if (y > maxZY) maxZY = y; }
        if (!(maxZY - minZY > 2 * EndBand)) return null;

        (float Y, float Z) End(bool bottom)
        {
            double sumY = 0; int n = 0; float z = float.MaxValue;
            for (int i = 0; i < members.Length; i++)
            {
                if (bottom ? zys[i] > minZY + EndBand : zys[i] < maxZY - EndBand) continue;
                var p = positions[members[i]];
                sumY += p.Y; n++;
                if (p.Z < z) z = p.Z;
            }
            return ((float)(sumY / n), z);
        }
        var lo = End(true);
        var hi = End(false);
        if (!(hi.Y > lo.Y)) return null;

        var contour = new List<(float Y, float Z)> { lo };
        float half = BinStep * 0.5f;
        for (float c = lo.Y + BinStep; c < hi.Y - half; c += BinStep)
        {
            float z = float.MaxValue;
            foreach (var vid in members)
            {
                var p = positions[vid];
                if (p.Y >= c - half && p.Y < c + half && p.Z < z) z = p.Z;
            }
            if (z < float.MaxValue) contour.Add((c, z));
        }
        contour.Add(hi);
        return contour;
    }

    /// <summary>How far the contour comes forward past the chord between its first and last points at or below
    /// <paramref name="navelY"/> (deformed). False when fewer than two points lie at or below the navel.</summary>
    public static bool TryComputeLowerBellyBulge(IReadOnlyList<(float Y, float Z)> contour, float navelY, out float value)
    {
        value = 0f;
        int last = -1;
        for (int i = 0; i < contour.Count && contour[i].Y <= navelY; i++) last = i;
        if (last < 1) return false;
        value = MaxPastChord(contour, 0, last, forward: true);
        return true;
    }

    /// <summary><see cref="TryComputeLowerBellyBulge"/> with its sign kept: the forward distance past the same chord
    /// when the contour comes out further than it caves in behind it, otherwise minus the distance it caves in. Zero
    /// for a contour lying on the chord. Unlike the bulge (never negative, so a caved-in front still reads a small
    /// positive wobble) this tells a lower belly that comes forward from one that falls back. False when fewer than
    /// two points lie at or below the navel.</summary>
    public static bool TryComputeLowerBellySignedBulge(IReadOnlyList<(float Y, float Z)> contour, float navelY, out float value)
    {
        value = 0f;
        int last = -1;
        for (int i = 0; i < contour.Count && contour[i].Y <= navelY; i++) last = i;
        if (last < 1) return false;
        float forward = MaxPastChord(contour, 0, last, forward: true);
        float back = MaxPastChord(contour, 0, last, forward: false);
        value = forward >= back ? forward : -back;
        return true;
    }

    /// <summary>True for the metrics that read key vertex A (the navel's height, or the reference point's depth).</summary>
    public static bool ReadsReferencePoint(MidlineProfileMetric metric) =>
        metric is MidlineProfileMetric.LowerBellyBulge or MidlineProfileMetric.LowerBellySignedBulge
            or MidlineProfileMetric.BellyLead;

    /// <summary>How far the contour comes forward past the chord between its first and last points (mons to sternum
    /// base): the bulge of the whole belly. False for fewer than three points.</summary>
    public static bool TryComputeBellySagitta(IReadOnlyList<(float Y, float Z)> contour, out float value)
    {
        value = 0f;
        if (contour == null || contour.Count < 3) return false;
        value = MaxPastChord(contour, 0, contour.Count - 1, forward: true);
        return true;
    }

    /// <summary>How far the contour dips back behind the chord from its most forward point to its last point: the
    /// step above a lower-belly pad (near zero for one smooth bulge). The most forward point is the first one with the
    /// minimum Z. 0 when that point is the last one. False for an empty contour.</summary>
    public static bool TryComputeBellyCrease(IReadOnlyList<(float Y, float Z)> contour, out float value)
    {
        value = 0f;
        if (contour == null || contour.Count == 0) return false;
        int peak = 0;
        for (int i = 1; i < contour.Count; i++) if (contour[i].Z < contour[peak].Z) peak = i;
        if (peak < contour.Count - 1) value = MaxPastChord(contour, peak, contour.Count - 1, forward: false);
        return true;
    }

    /// <summary>The largest distance (never negative) of contour points <paramref name="from"/>..<paramref name="to"/>
    /// in front of (<paramref name="forward"/>) or behind the chord between those two points.</summary>
    private static float MaxPastChord(IReadOnlyList<(float Y, float Z)> contour, int from, int to, bool forward)
    {
        var a = contour[from];
        var b = contour[to];
        float best = 0f;
        for (int i = from; i <= to; i++)
        {
            float t = (contour[i].Y - a.Y) / Math.Max(b.Y - a.Y, 1e-6f);
            float chordZ = a.Z + t * (b.Z - a.Z);
            float d = forward ? chordZ - contour[i].Z : contour[i].Z - chordZ;
            best = Math.Max(best, d);
        }
        return best;
    }

    /// <summary>How far the contour's most forward point sits in front of <paramref name="referenceZ"/> (deformed Z of
    /// the reference point; positive = the belly is further forward). False for an empty contour.</summary>
    public static bool TryComputeBellyLead(IReadOnlyList<(float Y, float Z)> contour, float referenceZ, out float value)
    {
        value = 0f;
        if (contour == null || contour.Count == 0) return false;
        float front = float.MaxValue;
        foreach (var p in contour) if (p.Z < front) front = p.Z;
        value = referenceZ - front;
        return true;
    }

    /// <summary>Front-to-back depth at the contour's most forward point: the most rearward vertex of
    /// <paramref name="shapePositions"/> with |X| &lt; <see cref="BackHalfWidth"/> within half a step of that height,
    /// minus the point's Z. False when no such vertex exists.</summary>
    public static bool TryComputeBellyDepth(IReadOnlyList<(float Y, float Z)> contour, Vector3[] shapePositions, out float value)
    {
        value = 0f;
        if (contour.Count == 0 || shapePositions == null) return false;
        var peak = contour[0];
        foreach (var p in contour) if (p.Z < peak.Z) peak = p;
        float half = BinStep * 0.5f, back = float.MinValue;
        foreach (var p in shapePositions)
            if (Math.Abs(p.X) < BackHalfWidth && Math.Abs(p.Y - peak.Y) < half && p.Z > back) back = p.Z;
        if (back == float.MinValue) return false;
        value = back - peak.Z;
        return true;
    }
}
