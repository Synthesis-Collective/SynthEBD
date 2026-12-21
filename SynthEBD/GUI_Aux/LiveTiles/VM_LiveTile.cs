using System.Windows;
using System.Windows.Threading;

namespace SynthEBD;

/// <summary>
/// One live tile's scene: a private <see cref="VM_CharacterViewer"/> showing the image window's preview
/// NPC with one (preset, weight) applied, bound to a <see cref="UC_LiveTileViewport"/>. The live
/// counterpart of a pair of <see cref="SpreadThumbnailRenderer"/> images.
///
/// <para><b>Same scene as the thumbnails.</b> The inputs come from the window's
/// <see cref="SceneInputsSnapshot"/> and the editor viewer's render settings, applied in the order the
/// offscreen renderer's scene builder uses: mesh paths load, then texture overrides, mesh overrides, the
/// preset morph, and finally the measurement overlay drawn on the deformed mesh. The morph is also
/// queued before the load so the first frame shown is already deformed.</para>
///
/// <para><b>Camera and lighting.</b> The camera starts at the thumbnails' fixed whole-body framing
/// (<see cref="SpreadThumbnailRenderer.ApplyThumbnailFraming"/>) facing the window's primary view, so a
/// tile does not jump when it goes live; the viewer never moves the camera on its own. The lights stay
/// fixed in the world, as in the editor's 3D preview, rather than turning with the camera as the
/// thumbnails' do.</para>
///
/// <para><b>Lifetime.</b> GL objects belong to the viewport's context, so teardown goes through the
/// view: <see cref="RequestShutdown"/> raises <see cref="ShutdownRequested"/>, and the viewport disposes
/// this VM with its context current. A tile whose viewport never attached disposes directly.</para>
/// </summary>
public sealed class VM_LiveTile : VM
{
    private readonly SceneInputsSnapshot _scene;
    private readonly MorphSet _morphs;
    private readonly Logger? _logger;
    private readonly string _logName;
    private Action<VM_CharacterViewer>? _overlay;
    private bool _postLoadApplied;
    private bool _disposed;

    internal VM_LiveTile(
        VM_CharacterViewer viewer,
        SceneInputsSnapshot scene,
        VM_CharacterViewer renderSettingsSource,
        BodySlideSetting preset,
        int weight,
        float azimuth,
        Action<VM_CharacterViewer>? overlay,
        Logger? logger,
        string logName)
    {
        Viewer = viewer;
        _scene = scene;
        _morphs = SynthEbdViewerHostState.ToMorphSet(preset);
        PresetLabel = preset.Label ?? "";
        Weight = weight;
        _overlay = overlay;
        _logger = logger;
        _logName = logName;

        CopyRenderSettings(renderSettingsSource);
        SpreadThumbnailRenderer.ApplyThumbnailFraming(Viewer.Camera, azimuth);
        Viewer.SceneCommitted += OnSceneCommitted;
    }

    public VM_CharacterViewer Viewer { get; }
    public string PresetLabel { get; }
    public int Weight { get; }

    /// <summary>True when the scene could not be loaded; the view shows a message instead.</summary>
    public bool LoadFailed { get; private set; }

    /// <summary>True when the viewport could not start OpenGL (no WGL_NV_DX_interop: Wine, VMs, RDP).</summary>
    public bool GlUnavailable { get; internal set; }

    /// <summary>Run by the viewport on a plain (non-drag) left click, so the cell's own click action
    /// still works while the cell is live. Set by the owning <see cref="LiveTileSlot"/>.</summary>
    internal Action? Click { get; set; }

    /// <summary>Raised by <see cref="RequestShutdown"/>; the attached viewport tears GL down and
    /// disposes this VM. </summary>
    internal event Action? ShutdownRequested;

    /// <summary>True while a viewport is subscribed to <see cref="ShutdownRequested"/>.</summary>
    internal bool HasView => ShutdownRequested != null;

    /// <summary>Starts loading the scene. Parsing runs off the UI thread; the GL upload happens on the
    /// viewport's first render ticks.</summary>
    internal async void StartLoad()
    {
        try
        {
            Viewer.BodyShape().ApplyMorphSet(_morphs, Weight);
            var identity = new NpcIdentity($"livetile:{PresetLabel}:{Weight}", PresetLabel);
            await Viewer.LoadAsync(identity, _scene.MeshPaths, _scene.OverrideHeadMeshAbsolutePath);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            LoadFailed = true;
            _logger?.LogError($"{_logName}: live tile for '{PresetLabel}' W{Weight} failed to load: "
                + ExceptionLogger.GetExceptionStack(ex));
        }
    }

    /// <summary>Replaces the measurement overlay (null clears it) and redraws it if the scene is up.</summary>
    internal void SetOverlay(Action<VM_CharacterViewer>? overlay)
    {
        _overlay = overlay;
        if (!_postLoadApplied || _disposed) return;
        ApplyOverlay();
    }

    /// <summary>Asks the attached viewport to tear down GL and dispose this VM, or disposes directly
    /// when no viewport ever attached (nothing was uploaded to a context).</summary>
    internal void RequestShutdown()
    {
        if (_disposed) return;
        if (ShutdownRequested != null) ShutdownRequested.Invoke();
        else Dispose();
    }

    /// <summary>The first commit is the base scene; the overrides, morph and overlay go on top of it
    /// outside the render callback (the viewport's pinning marshaller puts each GL call in its context).
    /// Later commits (a GL context reset rebuilds the scene) keep the viewer's own retained state.</summary>
    private void OnSceneCommitted()
    {
        if (_postLoadApplied) return;
        _postLoadApplied = true;
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null) ApplyPostLoad();
        else dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(ApplyPostLoad));
    }

    private void ApplyPostLoad()
    {
        if (_disposed) return;
        try
        {
            if (_scene.TextureOverrides is { Count: > 0 } textures) Viewer.ApplyTextureOverrides(textures);
            if (_scene.MeshOverrides is { Count: > 0 } meshes) Viewer.ApplyMeshOverrides(meshes);
            // Deform again now that the scene is committed, as the offscreen builder morphs after
            // its overrides: shapes the overrides added are at their base, and the queued morph
            // drained just before SceneCommitted, i.e. before the body-shape extension refreshed
            // its body source (.tri / OSDs) for this scene.
            Viewer.BodyShape().ApplyMorphSet(_morphs, Weight);
            ApplyOverlay();
        }
        catch (Exception ex)
        {
            _logger?.LogError($"{_logName}: live tile for '{PresetLabel}' W{Weight} failed after load: "
                + ExceptionLogger.GetExceptionStack(ex));
        }
    }

    private void ApplyOverlay()
    {
        try
        {
            if (_overlay != null)
            {
                _overlay(Viewer);
            }
            else
            {
                Viewer.BodyShape().SetMeasurementLines(Array.Empty<(OpenTK.Mathematics.Vector3, OpenTK.Mathematics.Vector3, OpenTK.Mathematics.Vector3, string?)>());
                Viewer.BodyShape().SetMeasurementRegionTint(null);
            }
        }
        catch (Exception ex)
        {
            _logger?.LogError($"{_logName}: live tile overlay for '{PresetLabel}' W{Weight} failed: "
                + ExceptionLogger.GetExceptionStack(ex));
        }
    }

    /// <summary>Scene scoping plus the editor viewer's render-quality state, the same fields the
    /// thumbnails' render requests carry.</summary>
    private void CopyRenderSettings(VM_CharacterViewer src)
    {
        var vm = Viewer;
        vm.AdditionalScopes = _scene.AdditionalScopes;
        vm.AdditionalDataFolders = _scene.AdditionalDataFolders;
        vm.VanillaLooseOverridesBsa = _scene.VanillaLooseOverridesBsa;
        vm.VanillaLooseOverridesModLoose = _scene.VanillaLooseOverridesModLoose;
        vm.AllowLoadOrderFallback = _scene.AllowLoadOrderFallback;
        if (_scene.Lighting != null) vm.SelectedLightingLayout = _scene.Lighting;
        if (_scene.Colors != null) vm.SelectedLightingColorScheme = _scene.Colors;
        vm.BackgroundColor = System.Windows.Media.Color.FromRgb(_scene.BackgroundRgb.R, _scene.BackgroundRgb.G, _scene.BackgroundRgb.B);

        vm.RenderMissingTextureAsWireframe = src.RenderMissingTextureAsWireframe;
        vm.EnableToneMapping = src.EnableToneMapping;
        vm.EnableShadows = src.EnableShadows;
        vm.EnableAmbientOcclusion = src.EnableAmbientOcclusion;
        vm.SsaoRadius = src.SsaoRadius;
        vm.SsaoBias = src.SsaoBias;
        vm.SsaoIntensity = src.SsaoIntensity;
        vm.SsaoThickness = src.SsaoThickness;
        vm.SsaoHairGap = src.SsaoHairGap;
        vm.EnableEyeCatchlight = src.EnableEyeCatchlight;
        vm.SubsurfaceStrength = src.SubsurfaceStrength;
        vm.SkinSaturationBoost = src.SkinSaturationBoost;
        vm.VignetteRadius = src.VignetteRadius;
        vm.VignetteIntensity = src.VignetteIntensity;
        vm.Exposure = src.Exposure;
        vm.TonemapHairRelief = src.TonemapHairRelief;
        vm.HairAlbedoCompensate = src.HairAlbedoCompensate;
        vm.DaylightBoost = src.DaylightBoost;
        vm.DaylightBoostIntensity = src.DaylightBoostIntensity;
        vm.EnableBloom = src.EnableBloom;
        vm.BloomIntensity = src.BloomIntensity;
    }

    /// <summary>Disposes the viewer. Called by the viewport with its context current, or directly when
    /// no viewport attached. Idempotent.</summary>
    public override void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Viewer.SceneCommitted -= OnSceneCommitted;
        ShutdownRequested = null;
        try
        {
            Viewer.Dispose();
        }
        catch (Exception ex)
        {
            _logger?.LogError($"{_logName}: disposing the live tile for '{PresetLabel}' W{Weight} failed: "
                + ExceptionLogger.GetExceptionStack(ex));
        }
        base.Dispose();
    }
}
