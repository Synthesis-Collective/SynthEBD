using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Wpf;

namespace SynthEBD;

/// <summary>
/// Miniature view-only 3D viewport embedded in an image-window cell ("Live Tile" mode), ported from
/// NPC Plugin Chooser 2's tile of the same name. Hosts a GLWpfControl bound to the cell's
/// <see cref="VM_LiveTile"/> and supports orbit (left-drag), pan (middle-drag) and zoom (wheel) --
/// nothing else: no lighting / render panels, picks, overlays editing or camera persistence.
///
/// <para><b>GL lifecycle.</b> Same invariants as <see cref="UC_CharacterViewer"/>: each control mints a
/// private context, and the bound viewer gets a <see cref="GlControlPinningMarshaller"/> so its GL work
/// outside the render callback (the post-load overrides and morph, the measurement overlay, teardown)
/// lands in THIS context rather than a sibling tile's -- object names collide across contexts. Teardown
/// is driven by <see cref="VM_LiveTile.ShutdownRequested"/>: <see cref="ShutdownGl"/> disposes the viewer
/// with this context current, then releases the context.</para>
///
/// <para><b>Click vs drag.</b> The cell's border selects the slice on a left click (a MouseBinding,
/// matched on mouse-down). A left mouse-down on the viewport is marked handled so that binding never
/// fires at the start of an orbit; a release without dragging runs the tile's
/// <see cref="VM_LiveTile.Click"/> instead, so a plain click still selects.</para>
/// </summary>
public partial class UC_LiveTileViewport : UserControl
{
    private VM_LiveTile? _tile;
    private VM_CharacterViewer? _viewer;
    private bool _glStarted;
    private bool _glFailed;
    private bool _firstRenderProcessed;
    private GlControlPinningMarshaller? _pinningMarshaller;

    private bool _leftDragActive;
    private Point _leftDragStart;
    private bool _leftDragMoved;

    // Private 4x MSAA FBO, blit-resolved into GLWpfControl's backbuffer (GLWpfControl exposes no MSAA
    // setting); tiles are small, so the edge quality is worth it. Falls back to direct rendering when
    // the FBO can't be completed.
    private int _msaaFbo = -1;
    private int _msaaColorRbo = -1;
    private int _msaaDepthRbo = -1;
    private (int W, int H) _msaaSize = (0, 0);
    private const int MsaaSamples = 4;

    /// <summary>Inherited attached property: set once on a window's cell container and every nested
    /// live tile picks it up. Inheritance is needed because each tile's own DataContext is its
    /// <see cref="VM_LiveTile"/>, which can't see the window's view model.</summary>
    public static readonly DependencyProperty SyncGroupProperty =
        DependencyProperty.RegisterAttached(
            "SyncGroup", typeof(LiveTileCameraSyncGroup), typeof(UC_LiveTileViewport),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.Inherits,
                (d, _) => (d as UC_LiveTileViewport)?.UpdateSyncMembership()));

    public static LiveTileCameraSyncGroup? GetSyncGroup(DependencyObject d) =>
        (LiveTileCameraSyncGroup?)d.GetValue(SyncGroupProperty);

    public static void SetSyncGroup(DependencyObject d, LiveTileCameraSyncGroup? value) =>
        d.SetValue(SyncGroupProperty, value);

    private LiveTileCameraSyncGroup? _joinedGroup;
    private OrbitCamera? _joinedCamera;

    public UC_LiveTileViewport()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += (_, _) => TryStartGl();
        GlControl.SizeChanged += (_, _) => TryStartGl();

        GlControl.MouseDown += GlControl_MouseDown;
        GlControl.MouseMove += GlControl_MouseMove;
        GlControl.MouseUp += GlControl_MouseUp;
        GlControl.MouseWheel += GlControl_MouseWheel;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_tile != null) _tile.ShutdownRequested -= ShutdownGl;

        _tile = DataContext as VM_LiveTile;
        _viewer = _tile?.Viewer;
        if (_tile != null)
        {
            _tile.ShutdownRequested += ShutdownGl;
            if (_glFailed) _tile.GlUnavailable = true;
        }

        InstallContextPinningMarshaller();
        UpdateSyncMembership();
        TryStartGl();
    }

    /// <summary>Registers this tile's camera with the inherited sync group (leaving any previous
    /// pairing first). A tile joining a locked group whose view the user has already moved adopts
    /// that view; otherwise it keeps the starting framing its VM set.</summary>
    private void UpdateSyncMembership()
    {
        var group = GetSyncGroup(this);
        var camera = group != null ? _viewer?.Camera : null;
        if (ReferenceEquals(group, _joinedGroup) && ReferenceEquals(camera, _joinedCamera)) return;

        LeaveSyncGroup();
        if (group != null && camera != null)
        {
            group.Join(camera);
            _joinedGroup = group;
            _joinedCamera = camera;
            group.TryAdoptLockedView(camera);
        }
    }

    private void LeaveSyncGroup()
    {
        if (_joinedGroup != null && _joinedCamera != null) _joinedGroup.Leave(_joinedCamera);
        _joinedGroup = null;
        _joinedCamera = null;
    }

    private void PublishUserCameraChange()
    {
        if (_joinedGroup != null && _joinedCamera != null) _joinedGroup.PublishUserChange(_joinedCamera);
    }

    // -------- Mouse: orbit / pan / zoom only --------

    private void GlControl_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_viewer == null) return;
        if (e.ChangedButton != MouseButton.Left && e.ChangedButton != MouseButton.Middle) return;
        var pos = e.GetPosition(GlControl);
        _viewer.Camera.OnMouseDown((float)pos.X, (float)pos.Y,
            e.LeftButton == MouseButtonState.Pressed,
            middleButton: e.MiddleButton == MouseButtonState.Pressed);
        GlControl.CaptureMouse();
        if (e.ChangedButton == MouseButton.Left)
        {
            _leftDragActive = true;
            _leftDragStart = pos;
            _leftDragMoved = false;
        }
        // Keep the cell's click binding (matched on mouse-down) from firing at the start of a drag;
        // a release without movement re-raises the click in MouseUp.
        e.Handled = true;
    }

    private void GlControl_MouseMove(object sender, MouseEventArgs e)
    {
        if (_viewer == null) return;
        var pos = e.GetPosition(GlControl);
        _viewer.Camera.OnMouseMove((float)pos.X, (float)pos.Y, (float)GlControl.ActualHeight);

        if (_leftDragActive
            && (Math.Abs(pos.X - _leftDragStart.X) >= SystemParameters.MinimumHorizontalDragDistance
                || Math.Abs(pos.Y - _leftDragStart.Y) >= SystemParameters.MinimumVerticalDragDistance))
        {
            _leftDragMoved = true;
        }

        // Capture is held for exactly the orbit / pan drags, so it gates the mirror (hover moves
        // don't touch the camera).
        if (GlControl.IsMouseCaptured) PublishUserCameraChange();
    }

    private void GlControl_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_viewer == null) return;
        _viewer.Camera.OnMouseUp();
        GlControl.ReleaseMouseCapture();

        bool wasClick = e.ChangedButton == MouseButton.Left && _leftDragActive && !_leftDragMoved;
        if (e.ChangedButton == MouseButton.Left)
        {
            _leftDragActive = false;
            _leftDragMoved = false;
        }
        if (wasClick) _tile?.Click?.Invoke();
    }

    private void GlControl_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_viewer == null) return;
        _viewer.Camera.OnMouseWheel(e.Delta);
        PublishUserCameraChange();
        // Keep the wheel from scrolling the window's cell list underneath.
        e.Handled = true;
    }

    // -------- GL init / render / teardown --------

    private void TryStartGl()
    {
        if (_glStarted || _glFailed) return;
        if (_tile == null || !IsLoaded) return;
        if (GlControl.ActualWidth <= 0 || GlControl.ActualHeight <= 0) return;

        if (_viewer!.RenderingUnavailable || VM_CharacterViewer.ForceRenderingUnavailableForTesting)
        {
            ShowGlUnavailable();
            return;
        }

        try
        {
            GlControl.Start(new GLWpfControlSettings { MajorVersion = 3, MinorVersion = 3, RenderContinuously = true });
        }
        catch (Exception ex)
        {
            // No WGL_NV_DX_interop (Wine, VMs, RDP): a permanent environment limit, so latch it rather
            // than rethrowing on every layout pass. The cell's images still work; say so in the tile.
            System.Diagnostics.Debug.WriteLine("UC_LiveTileViewport: GLWpfControl.Start failed: " + ex.Message);
            ShowGlUnavailable();
            return;
        }
        _glStarted = true;
        InstallContextPinningMarshaller();

        // GLWpfControl bug workaround: Start() registers its rendering hook only from
        // IsVisibleChanged, which never fires for an already-visible control.
        GlControl.Visibility = Visibility.Collapsed;
        GlControl.Visibility = Visibility.Visible;
    }

    private void ShowGlUnavailable()
    {
        _glFailed = true;
        if (_tile != null) _tile.GlUnavailable = true;
        GlControl.Visibility = Visibility.Collapsed;
        GlUnavailablePanel.Visibility = Visibility.Visible;
    }

    private void InstallContextPinningMarshaller()
    {
        if (_viewer == null || !_glStarted) return;
        if (_viewer.RenderThreadMarshaller is GlControlPinningMarshaller existing
            && ReferenceEquals(existing.Control, GlControl)) return;
        _viewer.RenderThreadMarshaller = _pinningMarshaller ??= new GlControlPinningMarshaller(GlControl,
            msg => System.Diagnostics.Debug.WriteLine("UC_LiveTileViewport: " + msg));
    }

    private void GlControl_OnRender(TimeSpan delta)
    {
        if (_viewer == null) return;
        // The context is already current inside GLWpfControl's Render callback: tell the marshaller,
        // so GL work reached from here (ProcessPendingScene draining a queued morph) skips MakeCurrent.
        var pinner = _viewer.RenderThreadMarshaller as GlControlPinningMarshaller;
        if (pinner != null) pinner.ContextAlreadyCurrent = true;
        try
        {
            RenderFrame();
        }
        finally
        {
            if (pinner != null) pinner.ContextAlreadyCurrent = false;
        }
    }

    private void RenderFrame()
    {
        if (_viewer == null) return;

        // Dead-context detection: GL was restarted while the viewer still holds IDs from the old
        // context (see UC_CharacterViewer.RenderFrame).
        if (!_firstRenderProcessed && _viewer.IsGlInitialized)
        {
            _viewer.HandleGlContextLoss();
            _msaaFbo = -1;
            _msaaColorRbo = -1;
            _msaaDepthRbo = -1;
            _msaaSize = (0, 0);
        }
        if (!_viewer.IsGlInitialized)
        {
            try
            {
                _viewer.InitializeGl(ModuleResourceLocator.ShaderDirectory);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("UC_LiveTileViewport InitializeGl failed: " + ex.Message);
                return;
            }
        }
        _firstRenderProcessed = true;

        _viewer.ProcessPendingScene();

        // Device pixels for the GL viewport (WPF logical units mis-size it on high-DPI displays).
        var src = PresentationSource.FromVisual(GlControl);
        double scaleX = src?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
        double scaleY = src?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;
        int w = Math.Max(1, (int)(GlControl.ActualWidth * scaleX));
        int h = Math.Max(1, (int)(GlControl.ActualHeight * scaleY));

        GL.GetInteger(GetPName.DrawFramebufferBinding, out int gwpfFbo);
        try
        {
            EnsureMsaaFbo(w, h);
            if (_msaaFbo > 0)
            {
                GL.BindFramebuffer(FramebufferTarget.Framebuffer, _msaaFbo);
                GL.Enable(EnableCap.Multisample);
                _viewer.Renderer.Render(_viewer.Camera, w, h);
                GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer, _msaaFbo);
                GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer, gwpfFbo);
                GL.BlitFramebuffer(0, 0, w, h, 0, 0, w, h, ClearBufferMask.ColorBufferBit, BlitFramebufferFilter.Nearest);
            }
            else
            {
                _viewer.Renderer.Render(_viewer.Camera, w, h);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("UC_LiveTileViewport Render failed: " + ex.Message);
        }
        finally
        {
            GL.BindFramebuffer(FramebufferTarget.Framebuffer, gwpfFbo);
        }
    }

    private void EnsureMsaaFbo(int width, int height)
    {
        if (_msaaFbo != -1 && _msaaSize == (width, height)) return;
        DestroyMsaaFbo();

        _msaaFbo = GL.GenFramebuffer();
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, _msaaFbo);

        _msaaColorRbo = GL.GenRenderbuffer();
        GL.BindRenderbuffer(RenderbufferTarget.Renderbuffer, _msaaColorRbo);
        GL.RenderbufferStorageMultisample(RenderbufferTarget.Renderbuffer, MsaaSamples, RenderbufferStorage.Rgba8, width, height);
        GL.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0,
            RenderbufferTarget.Renderbuffer, _msaaColorRbo);

        _msaaDepthRbo = GL.GenRenderbuffer();
        GL.BindRenderbuffer(RenderbufferTarget.Renderbuffer, _msaaDepthRbo);
        GL.RenderbufferStorageMultisample(RenderbufferTarget.Renderbuffer, MsaaSamples, RenderbufferStorage.Depth24Stencil8, width, height);
        GL.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthStencilAttachment,
            RenderbufferTarget.Renderbuffer, _msaaDepthRbo);

        var status = GL.CheckFramebufferStatus(FramebufferTarget.Framebuffer);
        if (status != FramebufferErrorCode.FramebufferComplete)
        {
            System.Diagnostics.Debug.WriteLine(
                $"UC_LiveTileViewport: MSAA FBO incomplete: {status} ({width}x{height}, samples={MsaaSamples}). Falling back to direct render.");
            DestroyMsaaFbo();
            return;
        }
        _msaaSize = (width, height);
    }

    private void DestroyMsaaFbo()
    {
        if (_msaaDepthRbo != -1) { GL.DeleteRenderbuffer(_msaaDepthRbo); _msaaDepthRbo = -1; }
        if (_msaaColorRbo != -1) { GL.DeleteRenderbuffer(_msaaColorRbo); _msaaColorRbo = -1; }
        if (_msaaFbo != -1) { GL.DeleteFramebuffer(_msaaFbo); _msaaFbo = -1; }
        _msaaSize = (0, 0);
    }

    /// <summary>Tears down the bound tile's GL resources with THIS control's context current, then
    /// releases the context itself (it must come last: the deletes need it alive). Invoked through
    /// <see cref="VM_LiveTile.ShutdownRequested"/> when the cell leaves live mode or the window closes.
    /// Idempotent. GLWpfControl allows Start() again after Dispose(), so the same control can host a
    /// fresh tile later.</summary>
    public void ShutdownGl()
    {
        LeaveSyncGroup();
        var tile = _tile;
        if (tile != null) tile.ShutdownRequested -= ShutdownGl;

        if (_glStarted)
        {
            try { GlControl.Context?.MakeCurrent(); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine("UC_LiveTileViewport.ShutdownGl: MakeCurrent failed: " + ex.Message); }
            try { DestroyMsaaFbo(); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine("UC_LiveTileViewport.ShutdownGl: MSAA teardown failed: " + ex.Message); }
        }

        tile?.Dispose();

        if (_glStarted)
        {
            try
            {
                GlControl.Dispose();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("UC_LiveTileViewport.ShutdownGl: GL context release failed: " + ex.Message);
            }
            _glStarted = false;
            _firstRenderProcessed = false;
            _pinningMarshaller = null;
        }
    }
}
