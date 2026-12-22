namespace SynthEBD;

/// <summary>
/// Live Tile support for one Body Type Profile image window (Show Spread, Show Sample, the annotation
/// Panel), ported from NPC Plugin Chooser 2. Any cell can swap its front / side images for one
/// miniature 3D viewport (<see cref="UC_LiveTileViewport"/>) that shows the same preset at the same
/// weight and can be rotated, moved and zoomed in place.
///
/// <para>Owns the window's <see cref="LiveTileCameraSyncGroup"/> (Lock 3D View), the per-cell
/// <see cref="LiveTileSlot"/>s, the toolbar's 3D / 2D toggle for every visible cell, and the count that
/// shows the lock toggle once two or more tiles are live. Live state is deliberately not remembered: the
/// window releases every tile whenever it rebuilds its cells (metric, sort, page, row membership), so a
/// change never pays a surprise re-render cost. Each live tile is its own GL context drawing
/// continuously; there is no cap.</para>
/// </summary>
public sealed class LiveTileHost : VM
{
    private readonly Func<VM_CharacterViewer> _viewerFactory;
    private readonly ThumbnailSceneSet _scenes;
    private readonly VM_CharacterViewer _renderSettingsSource;
    private readonly Func<string, BodySlideSetting?> _presetLookup;
    private readonly SpreadThumbnailRenderer _renderer;
    private readonly Func<float> _primaryAzimuth;
    private readonly Func<string> _overlayKey;
    private readonly Func<IEnumerable<LiveTileSlot>> _visibleSlots;
    private readonly Logger? _logger;
    private readonly string _logName;
    private readonly List<LiveTileSlot> _liveSlots = new();

    /// <param name="primaryAzimuth">The window's current front-or-back azimuth; a tile starts facing it.</param>
    /// <param name="overlayKey">The window's current overlay key (<see cref="SpreadThumbnailRenderer.JoinOverlay"/>, "" = none).</param>
    /// <param name="visibleSlots">The slots of the cells currently shown, for the toolbar's 3D / 2D toggle.</param>
    internal LiveTileHost(
        Func<VM_CharacterViewer> viewerFactory,
        ThumbnailSceneSet scenes,
        VM_CharacterViewer renderSettingsSource,
        Func<string, BodySlideSetting?> presetLookup,
        SpreadThumbnailRenderer renderer,
        Func<float> primaryAzimuth,
        Func<string> overlayKey,
        Func<IEnumerable<LiveTileSlot>> visibleSlots,
        Logger? logger,
        string logName)
    {
        _viewerFactory = viewerFactory;
        _scenes = scenes;
        _renderSettingsSource = renderSettingsSource;
        _presetLookup = presetLookup;
        _renderer = renderer;
        _primaryAzimuth = primaryAzimuth;
        _overlayKey = overlayKey;
        _visibleSlots = visibleSlots;
        _logger = logger;
        _logName = logName;

        ToggleAllCommand = new RelayCommand(_ => true, _ => ToggleAllVisible());
    }

    public LiveTileCameraSyncGroup SyncGroup { get; } = new();

    /// <summary>How many tiles in the window are live.</summary>
    public int LiveCount { get; private set; }

    /// <summary>Lock 3D View only matters with two or more live tiles.</summary>
    public bool ShowLockToggle => LiveCount >= 2;

    /// <summary>The state the 3D / 2D button will apply: "2D" when most visible cells are live, else
    /// "3D" (a 50/50 mix goes 3D).</summary>
    public string ToggleAllLabel { get; private set; } = "3D";

    public RelayCommand ToggleAllCommand { get; }

    /// <summary>A slot for one cell. <paramref name="click"/> runs when the user clicks (without
    /// dragging) on the cell's live tile, so the cell's ordinary click still works while live.</summary>
    internal LiveTileSlot CreateSlot(string presetLabel, int weight, Action? click)
        => new(this, presetLabel, weight, click);

    /// <summary>Turns every live tile back into images. Call before a window rebuilds or drops cells,
    /// while their viewports are still attached.</summary>
    internal void ReleaseAll()
    {
        foreach (var slot in _liveSlots.ToList()) slot.MakeStatic();
    }

    /// <summary>Which of the cells currently shown are live, by position, each with a detached copy of
    /// its camera's view (null = showing images). Take it before a rebuild that should keep the 3D
    /// view, then hand it to <see cref="RestoreLiveState"/> once the new cells exist.</summary>
    internal IReadOnlyList<OrbitCamera?> CaptureLiveState()
    {
        var state = new List<OrbitCamera?>();
        foreach (var slot in _visibleSlots())
        {
            OrbitCamera? view = null;
            if (slot.Tile is { } tile)
            {
                view = new OrbitCamera();
                view.CopyViewFrom(tile.Viewer.Camera);
            }
            state.Add(view);
        }
        return state;
    }

    /// <summary>Makes the cell at each position that was live in <paramref name="state"/> live again,
    /// starting at the camera view the cell in that position had. Positions the new layout no longer
    /// has are dropped.</summary>
    internal void RestoreLiveState(IReadOnlyList<OrbitCamera?> state)
    {
        if (state.All(v => v == null)) return;
        var slots = _visibleSlots().ToList();
        for (int i = 0; i < slots.Count && i < state.Count; i++)
        {
            if (state[i] is { } view) slots[i].MakeLive(view);
        }
    }

    /// <summary>Turns the live tiles of <paramref name="presetLabel"/> back into images (the preset left
    /// the window).</summary>
    internal void ReleaseWhere(Func<LiveTileSlot, bool> predicate)
    {
        foreach (var slot in _liveSlots.Where(predicate).ToList()) slot.MakeStatic();
    }

    /// <summary>Redraws every live tile's measurement overlay for the window's current overlay key
    /// (Show Measurements toggled, or the metric it draws changed).</summary>
    internal void RefreshOverlays()
    {
        var key = _overlayKey();
        foreach (var slot in _liveSlots) slot.Tile?.SetOverlay(_renderer.BuildLiveOverlay(key));
    }

    /// <param name="initialView">Camera view to start at instead of the thumbnails' framing.</param>
    internal VM_LiveTile? CreateTile(LiveTileSlot slot, OrbitCamera? initialView = null)
    {
        var preset = _presetLookup(slot.PresetLabel);
        if (preset == null)
        {
            _logger?.LogMessage($"{_logName}: preset '{slot.PresetLabel}' is no longer in the BodySlide list; no live tile.");
            return null;
        }
        VM_CharacterViewer? viewer = null;
        try
        {
            viewer = _viewerFactory();
            var tile = new VM_LiveTile(viewer, _scenes.For(slot.Weight), _renderSettingsSource, preset, slot.Weight,
                _primaryAzimuth(), _renderer.BuildLiveOverlay(_overlayKey()), _logger, _logName);
            if (initialView != null) tile.Viewer.Camera.CopyViewFrom(initialView);
            tile.StartLoad();
            return tile;
        }
        catch (Exception ex)
        {
            viewer?.Dispose();
            _logger?.LogError($"{_logName}: could not create a live tile for '{slot.PresetLabel}' W{slot.Weight}: "
                + ExceptionLogger.GetExceptionStack(ex));
            return null;
        }
    }

    internal void HandleSlotChanged(LiveTileSlot slot)
    {
        if (slot.IsLive) { if (!_liveSlots.Contains(slot)) _liveSlots.Add(slot); }
        else _liveSlots.Remove(slot);
        LiveCount = _liveSlots.Count;
        UpdateToggleAllLabel();
    }

    /// <summary>Recomputes <see cref="ToggleAllLabel"/>; windows call it after rebuilding their cells.</summary>
    internal void UpdateToggleAllLabel()
    {
        var visible = _visibleSlots().ToList();
        int live = visible.Count(s => s.IsLive);
        ToggleAllLabel = visible.Count > 0 && live * 2 > visible.Count ? "2D" : "3D";
    }

    private void ToggleAllVisible()
    {
        bool makeLive = ToggleAllLabel == "3D";
        foreach (var slot in _visibleSlots().ToList())
        {
            if (makeLive) slot.MakeLive();
            else slot.MakeStatic();
        }
    }

    public override void Dispose()
    {
        ReleaseAll();
        SyncGroup.Dispose();
        base.Dispose();
    }
}

/// <summary>One cell's Live Tile state: null <see cref="Tile"/> shows the cell's images, a tile shows
/// its viewport. Toggled from the cell's context menu or the window's 3D / 2D button.</summary>
public sealed class LiveTileSlot : VM
{
    private readonly LiveTileHost _host;
    private readonly Action? _click;

    internal LiveTileSlot(LiveTileHost host, string presetLabel, int weight, Action? click)
    {
        _host = host;
        _click = click;
        PresetLabel = presetLabel;
        Weight = weight;
        ToggleCommand = new RelayCommand(_ => true, _ =>
        {
            if (IsLive) MakeStatic();
            else MakeLive();
        });
    }

    public string PresetLabel { get; }
    public int Weight { get; }

    public VM_LiveTile? Tile { get; private set; }
    public bool IsLive => Tile != null;
    public string ToggleHeader => IsLive ? "Make Image" : "Make Live Tile";
    public RelayCommand ToggleCommand { get; }

    /// <param name="initialView">Camera view to start at; null for the thumbnails' framing.</param>
    internal void MakeLive(OrbitCamera? initialView = null)
    {
        if (IsLive) return;
        var tile = _host.CreateTile(this, initialView);
        if (tile == null) return;
        tile.Click = RaiseClick;
        Tile = tile;
        _host.HandleSlotChanged(this);
    }

    internal void MakeStatic()
    {
        var tile = Tile;
        if (tile == null) return;
        // Shut down while the viewport is still bound: clearing Tile removes it from the tree and
        // drops its DataContext, after which it could no longer release its own GL context.
        tile.RequestShutdown();
        Tile = null;
        _host.HandleSlotChanged(this);
    }

    /// <summary>A plain click on the live viewport: the cell's ordinary click action.</summary>
    internal void RaiseClick() => _click?.Invoke();
}
