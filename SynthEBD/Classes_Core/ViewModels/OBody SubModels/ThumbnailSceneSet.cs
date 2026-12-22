namespace SynthEBD;

/// <summary>
/// The scenes a Body Type Profile image window (Show Spread, Show Sample, the annotation Panel)
/// renders on: one per weight slot that has its own preview NPC, plus the base scene the window
/// opened with.
///
/// <para><b>Why per weight.</b> An NPC's FaceGen head is baked with its neck fitted to that NPC's
/// record weight, and neither the engine nor the renderer re-fits it. A tile whose body is morphed to
/// weight 0 under the head of a weight-100 NPC therefore shows a neck seam, exactly as the game would.
/// Rendering each tile on an NPC whose own weight matches the tile's keeps the head and body in step.</para>
///
/// <para><see cref="For"/> never fails: a weight with no scene of its own uses the nearest weight that
/// has one, and the base scene when none does. Immutable once built, so it can be read from any thread.</para>
/// </summary>
internal sealed class ThumbnailSceneSet
{
    private readonly IReadOnlyDictionary<int, SceneInputsSnapshot> _byWeight;

    /// <summary>The scene the window opened with (the editor viewer's). Supplies everything that is not
    /// per NPC: lighting, colors, background, asset scopes.</summary>
    internal SceneInputsSnapshot Base { get; }

    /// <param name="byWeight">Scenes keyed by the weight slot they were built for; may be empty.</param>
    internal ThumbnailSceneSet(SceneInputsSnapshot baseScene, IReadOnlyDictionary<int, SceneInputsSnapshot>? byWeight = null)
    {
        Base = baseScene;
        _byWeight = byWeight ?? new Dictionary<int, SceneInputsSnapshot>();
    }

    /// <summary>Weight slots that have a scene of their own.</summary>
    internal IEnumerable<int> Weights => _byWeight.Keys;

    /// <summary>The scene to render a tile at <paramref name="weight"/> on.</summary>
    internal SceneInputsSnapshot For(int weight)
    {
        int? key = NearestWeight(_byWeight.Keys, weight);
        return key.HasValue ? _byWeight[key.Value] : Base;
    }

    /// <summary>The weight slot <see cref="For"/> actually uses for <paramref name="weight"/>; null when
    /// it falls back to the base scene.</summary>
    internal int? ResolvedWeight(int weight) => NearestWeight(_byWeight.Keys, weight);

    /// <summary>The entry of <paramref name="available"/> closest to <paramref name="weight"/> (an exact
    /// match first; a tie goes to the lower weight); null when there are none.</summary>
    internal static int? NearestWeight(IEnumerable<int> available, int weight)
    {
        int? best = null;
        foreach (int w in available)
        {
            if (best == null) { best = w; continue; }
            int d = Math.Abs(w - weight), bestD = Math.Abs(best.Value - weight);
            if (d < bestD || (d == bestD && w < best.Value)) best = w;
        }
        return best;
    }
}
