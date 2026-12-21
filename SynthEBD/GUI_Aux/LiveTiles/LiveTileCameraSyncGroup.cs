using System.Reactive.Linq;
using Noggog;
using ReactiveUI;

namespace SynthEBD;

/// <summary>
/// "Lock 3D View" state for one image window's live tiles (Show Spread, Show Sample, the annotation
/// Panel). Each <see cref="UC_LiveTileViewport"/> in the window joins with its camera through the
/// inherited <see cref="UC_LiveTileViewport.SyncGroupProperty"/>; while <see cref="IsLocked"/> is set,
/// a user orbit / pan / zoom on any tile is copied onto every other member.
///
/// <para><b>One pivot mode.</b> Ported from NPC Plugin Chooser 2, which also offers an "own center"
/// mode because each of its mugshots is auto-framed around its own face. Every tile here starts from
/// the same fixed whole-body framing the thumbnails use (<see cref="SpreadThumbnailRenderer"/>), so
/// replaying the leader's change from each tile's own framing gives exactly the absolute copy, and only
/// that is implemented.</para>
///
/// <para><b>Only user changes are mirrored.</b> The viewport calls <see cref="PublishUserChange"/> from
/// its mouse handlers rather than this class listening to <c>OrbitCamera.ViewChanged</c>: that event also
/// fires for the framing a tile applies to itself when its scene commits, so turning one more tile live
/// would snap every locked tile back to the starting view.</para>
/// </summary>
public sealed class LiveTileCameraSyncGroup : VM
{
    private readonly List<OrbitCamera> _members = new();

    // The camera the user last moved: the view a locked group converges on. Cleared when its tile
    // leaves, so a pose from tiles that are gone is never imposed on the next set.
    private OrbitCamera? _leader;

    /// <summary>Not persisted: every window starts locked.</summary>
    public bool IsLocked { get; set; } = true;

    public LiveTileCameraSyncGroup()
    {
        // Re-locking snaps everyone to the last-moved tile, so the change shows at once rather
        // than on the next drag.
        this.WhenAnyValue(x => x.IsLocked)
            .Skip(1)
            .Where(locked => locked)
            .Subscribe(_ => { if (_leader != null) Broadcast(_leader); })
            .DisposeWith(this);
    }

    public void Join(OrbitCamera camera)
    {
        if (!_members.Contains(camera)) _members.Add(camera);
    }

    public void Leave(OrbitCamera camera)
    {
        _members.Remove(camera);
        if (ReferenceEquals(_leader, camera)) _leader = null;
    }

    /// <summary>Called after the user moves <paramref name="source"/>'s camera.</summary>
    public void PublishUserChange(OrbitCamera source)
    {
        _leader = source;
        if (IsLocked) Broadcast(source);
    }

    /// <summary>When locked and another member has been moved by the user, copies that view onto
    /// <paramref name="target"/> and returns true. Called right after a tile frames itself.</summary>
    public bool TryAdoptLockedView(OrbitCamera target)
    {
        if (!IsLocked || _leader == null || ReferenceEquals(_leader, target)) return false;
        target.CopyViewFrom(_leader);
        return true;
    }

    private void Broadcast(OrbitCamera source)
    {
        foreach (var member in _members)
        {
            if (!ReferenceEquals(member, source)) member.CopyViewFrom(source);
        }
    }
}
