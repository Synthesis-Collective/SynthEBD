using System.Diagnostics;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SkyRender.Offscreen;
using SkyRender.Character.Offscreen;

namespace SynthEBD;

/// <summary>
/// Offscreen thumbnail renderer shared by the Body Type Profile editor's image-grid windows (Show
/// Spread and the annotation queue's Panel): renders (preset, weight, view angle, measurement
/// overlay) images of the preview NPC for each image's weight (<see cref="ThumbnailSceneSet"/>) and caches them for the owning window's lifetime.
///
/// <para><b>Rendering.</b> Uses the app's single shared <see cref="IOffscreenRenderer"/> (a FIFO queue
/// on its own GL thread) rather than live viewers — the Compare window already warns against more
/// concurrent GL contexts. The pump feeds it one request at a time, always choosing the first
/// still-missing image in the owner's <c>wantedKeys</c> order, so a change of metric, view or page
/// re-prioritizes immediately instead of waiting behind a backlog. After every image the owner's
/// <c>imageReady</c> callback runs so it can push images into its cells.</para>
///
/// <para><b>Camera.</b> Every image uses one fixed <see cref="CameraFraming.OrbitState"/> framing the
/// whole body. Auto-framing (<see cref="CameraFraming.MeshAware"/>) would fit each body's own bounds,
/// scaling a large preset down and a small one up — hiding exactly the size differences being judged.</para>
/// </summary>
internal sealed class SpreadThumbnailRenderer : IDisposable
{
    /// <summary>Azimuths in the orbit camera's convention: 180 faces the character's front
    /// (Skyrim characters face -Z), 0 its back, 90 its side.</summary>
    internal const float FrontAzimuth = 180f;
    internal const float BackAzimuth = 0f;
    internal const float SideAzimuth = 90f;

    /// <summary>Whole-body framing at model scale 1: the body spans roughly Y 0..128 (the head sits at
    /// Y 120), so the camera orbits the midpoint and backs off far enough for the orbit camera's 25°
    /// vertical FOV to fit ~140 units of height (70 / tan 12.5° ≈ 316).</summary>
    private const float CameraTargetY = 64f;
    private const float CameraDistance = 320f;

    /// <summary>Render size per image at <see cref="ResolutionScale"/> 1; 5:9 portrait to suit a
    /// standing body. The view scales the image to the cell.</summary>
    internal const int BaseImageWidth = 240;
    internal const int BaseImageHeight = 432;

    /// <summary>Allowed <see cref="ResolutionScale"/> values, offered by each window's Resolution picker.</summary>
    internal static readonly IReadOnlyList<int> ResolutionScales = new[] { 1, 2, 3 };
    internal const int DefaultResolutionScale = 2;

    internal static int ClampResolutionScale(int scale) => Math.Clamp(scale, ResolutionScales[0], ResolutionScales[^1]);

    /// <summary>Multiplier on <see cref="BaseImageWidth"/> x <see cref="BaseImageHeight"/>. Changing it
    /// drops every cached image (and discards the one in flight), so the owner re-pumps afterwards.</summary>
    internal int ResolutionScale
    {
        get => _resolutionScale;
        set
        {
            int clamped = ClampResolutionScale(value);
            if (clamped == _resolutionScale) return;
            _resolutionScale = clamped;
            _images.Clear();
            _cacheGeneration++;
        }
    }
    private int _resolutionScale = DefaultResolutionScale;

    /// <summary>Bumped whenever the cache is invalidated, so a render that started before the
    /// change is thrown away instead of landing at the old size.</summary>
    private int _cacheGeneration;

    internal int ImageWidth => BaseImageWidth * _resolutionScale;
    internal int ImageHeight => BaseImageHeight * _resolutionScale;

    /// <summary>Overlay is the measurement-line set drawn on the image ("" = none; see
    /// <see cref="JoinOverlay"/>), so toggling Show Measurements, or switching metric with it on,
    /// caches a separate image.</summary>
    internal readonly record struct RenderKey(string PresetLabel, int Weight, float Azimuth, string Overlay);

    private readonly Logger _logger;
    private readonly string _logName;
    private readonly ThumbnailSceneSet _scenes;
    private readonly VM_CharacterViewer _renderSettingsSource;
    private readonly Func<string, BodySlideSetting?> _presetLookup;
    private readonly Func<IEnumerable<RenderKey>> _wantedKeys;
    private readonly Action _imageReady;
    private readonly IReadOnlyDictionary<string, NamedKeyVertex> _keyVertsByName;
    private readonly OverlayRegionResolver _regionResolver;
    private readonly IReadOnlyDictionary<string, VM_BodyTypeProfile.MeasurementLineSpec> _lineSpecs;
    private readonly Dictionary<RenderKey, BitmapSource?> _images = new();
    private readonly CancellationTokenSource _cts = new();
    private bool _pumping;
    private bool _loggedFirstRender;
    private bool _loggedFirstOverlay;
    private readonly string _bodyTypeName;

    /// <summary>Per overlay key, the shapes its measurements need that the last rendered body lacked.
    /// UI thread only.</summary>
    private readonly Dictionary<string, IReadOnlyList<string>> _missingShapesByOverlay = new(StringComparer.Ordinal);

    /// <summary>What an overlay hook found, written on the thread that ran it.</summary>
    private sealed class OverlayDiagnostics
    {
        /// <summary>One-line summary for the log.</summary>
        public string? Summary;
        public IReadOnlyList<string> MissingShapes = Array.Empty<string>();
    }

    /// <param name="logName">Window name prefixed to log lines ("Show Spread").</param>
    /// <param name="wantedKeys">Every image the owner wants, highest priority first. Re-read after
    /// every render; duplicates are fine.</param>
    /// <param name="imageReady">Runs on the UI thread after each image lands in the cache.</param>
    internal SpreadThumbnailRenderer(
        VM_BodyTypeProfile profile,
        ThumbnailSceneSet scenes,
        VM_CharacterViewer renderSettingsSource,
        Func<string, BodySlideSetting?> presetLookup,
        Logger logger,
        string logName,
        Func<IEnumerable<RenderKey>> wantedKeys,
        Action imageReady)
    {
        _scenes = scenes;
        _renderSettingsSource = renderSettingsSource;
        _presetLookup = presetLookup;
        _logger = logger;
        _logName = logName;
        _wantedKeys = wantedKeys;
        _imageReady = imageReady;
        _bodyTypeName = profile.BodyTypeName?.Trim() ?? "";
        (_keyVertsByName, _regionResolver, _lineSpecs) = profile.SnapshotMeasurementOverlayInputs();
    }

    /// <summary>Cache key string for an overlay drawing <paramref name="measurementNames"/>' lines.</summary>
    internal static string JoinOverlay(IEnumerable<string> measurementNames) => string.Join('\u001f', measurementNames);

    /// <summary>Puts <paramref name="camera"/> at the fixed whole-body framing every image uses, facing
    /// <paramref name="azimuth"/>, so a live tile (<see cref="VM_LiveTile"/>) starts where its images were.</summary>
    internal static void ApplyThumbnailFraming(OrbitCamera camera, float azimuth)
    {
        camera.Distance = CameraDistance;
        camera.Azimuth = azimuth;
        camera.Elevation = 0f;
        camera.Target = new OpenTK.Mathematics.Vector3(0f, CameraTargetY, 0f);
    }

    /// <summary>The measurement overlay for <paramref name="overlay"/> (a <see cref="JoinOverlay"/> key) as
    /// a hook a live tile runs on its own deformed viewer; null for no overlay. Same drawing as the images'.</summary>
    internal Action<VM_CharacterViewer>? BuildLiveOverlay(string overlay)
    {
        if (overlay.Length == 0) return null;
        return BuildMeasurementOverlayHook(overlay.Split('\u001f'), new OverlayDiagnostics());
    }

    /// <summary>The cached image for a key: Ready is false while it has not rendered yet; a ready
    /// null image means the render failed.</summary>
    internal (bool Ready, BitmapSource? Image) Lookup(string presetLabel, int weight, float azimuth, string overlay)
        => _images.TryGetValue(new RenderKey(presetLabel, weight, azimuth, overlay), out var img) ? (true, img) : (false, null);

    /// <summary>"Rendering done / wanted..." over <paramref name="keys"/>, plus why their measurement overlay
    /// draws nothing when the body lacks the shapes it is measured on. "" when there is nothing to say.</summary>
    internal string DescribeProgress(IEnumerable<RenderKey> keys)
    {
        var wanted = keys.Distinct().ToList();
        int done = wanted.Count(k => _images.ContainsKey(k));
        string progress = done < wanted.Count ? $"Rendering {done} / {wanted.Count}..." : "";
        var missing = wanted.Select(k => k.Overlay).Distinct()
            .SelectMany(o => _missingShapesByOverlay.TryGetValue(o, out var shapes) ? shapes : Array.Empty<string>())
            .Distinct().ToList();
        return missing.Count == 0 ? progress : $"{DescribeMissingShapes(_bodyTypeName, missing)} {progress}".TrimEnd();
    }

    /// <summary>User-facing reason an overlay is missing (<see cref="OverlayRegionResolver.FindMissingShapes"/>).</summary>
    internal static string DescribeMissingShapes(string bodyTypeName, IReadOnlyList<string> missingShapes)
        => $"Measurements can't be drawn: the {bodyTypeName} rules measure the body shape "
            + string.Join(", ", missingShapes.Select(s => $"\"{s}\"")) + ", which the body shown does not have.";

    /// <summary>Renders missing images one at a time on the UI thread's async flow (the renderer does
    /// the GL work on its own thread). Re-reads the wanted list after every image, so the owner's
    /// current view always renders first. Re-entrant calls while running are no-ops.</summary>
    internal async void Pump()
    {
        if (_pumping) return;
        _pumping = true;
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                RenderKey? next = null;
                foreach (var k in _wantedKeys())
                {
                    if (!_images.ContainsKey(k)) { next = k; break; }
                }
                if (next == null) break;

                BitmapSource? image = null;
                int generation = _cacheGeneration;
                try
                {
                    image = await RenderAsync(next.Value);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger?.LogError($"{_logName}: render of '{next.Value.PresetLabel}' W{next.Value.Weight} failed: "
                        + ExceptionLogger.GetExceptionStack(ex));
                }
                if (_cts.IsCancellationRequested) break;
                if (generation != _cacheGeneration) continue; // resolution changed mid-render
                _images[next.Value] = image;
                _imageReady();
            }
        }
        catch (Exception ex)
        {
            _logger?.LogError($"{_logName}: render queue stopped: " + ExceptionLogger.GetExceptionStack(ex));
        }
        finally
        {
            _pumping = false;
        }
    }

    private async Task<BitmapSource?> RenderAsync(RenderKey key)
    {
        var preset = _presetLookup(key.PresetLabel);
        if (preset == null)
        {
            _logger?.LogMessage($"{_logName}: preset '{key.PresetLabel}' is no longer in the BodySlide list; skipping its render.");
            return null;
        }

        // The NPC whose weight matches this image's, so its baked head fits the morphed body's neck.
        var scene = _scenes.For(key.Weight);
        var vm = _renderSettingsSource;
        var overlayDiag = new OverlayDiagnostics();
        int width = ImageWidth, height = ImageHeight;
        var request = new NpcRenderRequest
        {
            MeshPaths = scene.MeshPaths,
            OverrideHeadMeshAbsolutePath = scene.OverrideHeadMeshAbsolutePath,
            TextureOverrides = scene.TextureOverrides,
            MeshOverrides = scene.MeshOverrides,
            Width = width,
            Height = height,
            Lighting = LightingForAzimuth(scene.Lighting, key.Azimuth),
            Colors = scene.Colors,
            BackgroundRgb = scene.BackgroundRgb,
            Camera = new CameraFraming.OrbitState(CameraDistance, key.Azimuth, 0f, 0f, CameraTargetY, 0f),
            Cancellation = _cts.Token,
            AdditionalScopes = scene.AdditionalScopes,
            AdditionalDataFolders = scene.AdditionalDataFolders,
            VanillaLooseOverridesBsa = scene.VanillaLooseOverridesBsa,
            VanillaLooseOverridesModLoose = scene.VanillaLooseOverridesModLoose,
            AllowLoadOrderFallback = scene.AllowLoadOrderFallback,
            // Same render-quality state as the editor's live viewer, as the software fallback does.
            RenderMissingTextureAsWireframe = vm.RenderMissingTextureAsWireframe,
            EnableToneMapping = vm.EnableToneMapping,
            EnableShadows = vm.EnableShadows,
            EnableAmbientOcclusion = vm.EnableAmbientOcclusion,
            SsaoRadius = vm.SsaoRadius,
            SsaoBias = vm.SsaoBias,
            SsaoIntensity = vm.SsaoIntensity,
            SsaoThickness = vm.SsaoThickness,
            SsaoHairGap = vm.SsaoHairGap,
            EnableEyeCatchlight = vm.EnableEyeCatchlight,
            SubsurfaceStrength = vm.SubsurfaceStrength,
            SkinSaturationBoost = vm.SkinSaturationBoost,
            VignetteRadius = vm.VignetteRadius,
            VignetteIntensity = vm.VignetteIntensity,
            Exposure = vm.Exposure,
            TonemapHairRelief = vm.TonemapHairRelief,
            HairAlbedoCompensate = vm.HairAlbedoCompensate,
            DaylightBoost = vm.DaylightBoost,
            DaylightBoostIntensity = vm.DaylightBoostIntensity,
            EnableBloom = vm.EnableBloom,
            BloomIntensity = vm.BloomIntensity,
            MissingMeshPathsOut = new List<string>(),
            // The preset is applied on the offscreen viewer through its body-shape extension, then the
            // measurement overlay (if any) is computed from that deformed geometry.
            BeforeDraw = WithPresetMorph(SynthEbdViewerHostState.ToMorphSet(preset), key.Weight,
                key.Overlay.Length == 0 ? null : BuildMeasurementOverlayHook(key.Overlay.Split('\u001f'), overlayDiag)),
        };

        var sw = Stopwatch.StartNew();
        byte[] bgra = await FallbackPreviewControllerRegistry.SharedRenderer.RenderToBgra32Async(request);
        sw.Stop();
        if (key.Overlay.Length > 0) _missingShapesByOverlay[key.Overlay] = overlayDiag.MissingShapes;
        if (key.Overlay.Length > 0 && !_loggedFirstOverlay)
        {
            _loggedFirstOverlay = true;
            _logger?.LogMessage($"{_logName}: first measurement overlay ('{key.PresetLabel}' W{key.Weight}): "
                + (overlayDiag.Summary ?? "hook never ran"));
        }
        if (!_loggedFirstRender)
        {
            _loggedFirstRender = true;
            _logger?.LogMessage($"{_logName}: first render took {sw.ElapsedMilliseconds} ms "
                + $"({width}x{height}, {request.MissingMeshPathsOut!.Count} missing mesh(es)).");
        }

        int stride = width * 4;
        if (bgra == null || bgra.Length < stride * height) return null;
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, bgra, stride);
        bitmap.Freeze();
        return bitmap;
    }

    /// <summary>The scene's lighting layout turned with the camera: every light's azimuth is offset by
    /// how far <paramref name="cameraAzimuth"/> sits from <see cref="FrontAzimuth"/>. Rotating camera
    /// and lights together by the same angle is the same picture as turning the model on a turntable
    /// under fixed studio lights, so the side and back views are lit the way the front view is rather
    /// than showing the model's unlit far side. Image-based reflections still come from the world.</summary>
    private static SkyRender.LightingLayout? LightingForAzimuth(SkyRender.LightingLayout? layout, float cameraAzimuth)
    {
        if (layout == null) return null;
        double offset = cameraAzimuth - FrontAzimuth;
        if (offset == 0) return layout;

        var turned = layout.Clone();
        turned.KeyAzimuth = WrapDegrees(layout.KeyAzimuth + offset);
        turned.FillAzimuth = WrapDegrees(layout.FillAzimuth + offset);
        turned.RimAzimuth = WrapDegrees(layout.RimAzimuth + offset);
        return turned;
    }

    private static double WrapDegrees(double degrees) => ((degrees % 360) + 360) % 360;

    /// <summary>Builds the offscreen <see cref="NpcRenderRequest.BeforeDraw"/> hook that draws
    /// <paramref name="measurementNames"/>' lines on the render's own deformed mesh. Key vertices
    /// resolve through <see cref="MeasurementMath.TryResolveKeyVertex"/> -- the same resolution the
    /// scan used for this preset -- rather than the live preview's cached indices, which belong to a
    /// different body; regions resolve against this render's body too
    /// (<see cref="OverlayRegionResolver"/>). Runs on the render thread, so it only reads the snapshots
    /// taken at open time. RegionVolume measurements have no line geometry; they, and measurements whose key
    /// vertices come from a Region, instead tint that region's surface translucent cyan
    /// (<see cref="VM_BodyTypeProfile.AppendMeasurementRegionTint"/>).
    /// <para><paramref name="diag"/> receives a one-line summary (specs found, each vertex ref's
    /// resolution, segment count, region tints, loaded shapes -- or the exception) for the caller to
    /// log on the UI thread, so an overlay that renders nothing says why.</para></summary>
    /// <summary>The render's BeforeDraw: applies <paramref name="morphs"/> at <paramref name="weight"/> (immediate
    /// on the offscreen viewer, whose scene is built), then runs <paramref name="overlay"/> against the deformed
    /// geometry.</summary>
    private static Action<VM_CharacterViewer> WithPresetMorph(MorphSet morphs, int weight, Action<VM_CharacterViewer>? overlay)
        => vm =>
        {
            vm.BodyShape().ApplyMorphSet(morphs, weight);
            overlay?.Invoke(vm);
        };

    private Action<VM_CharacterViewer> BuildMeasurementOverlayHook(IReadOnlyList<string> measurementNames,
        OverlayDiagnostics diag)
    {
        var keyVerts = _keyVertsByName;
        var regionResolver = _regionResolver;
        var allSpecs = _lineSpecs;
        var specs = measurementNames
            .Where(n => allSpecs.ContainsKey(n))
            .Select(n => (Name: n, Spec: allSpecs[n]))
            .ToList();
        var regionNames = OverlayRegionResolver.CollectRegionNames(specs.Select(s => s.Name), allSpecs, keyVerts);
        return vm =>
        {
            var refResults = new List<string>();
            try
            {
                var loadedShapes = vm.GetCurrentShapeVertexCounts().Keys;
                diag.MissingShapes = regionResolver.FindMissingShapes(specs.Select(s => s.Name), allSpecs, keyVerts, loadedShapes);

                // From this scene's own body, never the editor viewer's: that one may still be loading.
                var regions = regionResolver.Resolve(regionNames,
                    (shape, weight) => vm.BodyShape().GetZeroedShapePositions(shape, weight),
                    shape => vm.GetShapeIndices(shape));

                OpenTK.Mathematics.Vector3? Resolve(string refName)
                {
                    OpenTK.Mathematics.Vector3? r = MeasurementMath.TryResolveKeyVertex(refName, keyVerts,
                        (shape, idx) => vm.TryGetCurrentVertex(shape, idx, out var p) ? p : null,
                        shape => vm.GetShapePositions(shape),
                        shape => vm.GetShapeBoneInfo(shape),
                        regions,
                        shape => vm.BodyShape().GetZeroedShapePositions(shape, 0),
                        shape => vm.GetShapeIndices(shape),
                        out var pos)
                        ? pos
                        : null;
                    if (!string.IsNullOrEmpty(refName))
                        refResults.Add(refName + (r.HasValue ? "=ok" : "=UNRESOLVED"));
                    return r;
                }

                // A Girth draws its tape path, measured on this render's own deformed mesh.
                int AppendGirth(VM_BodyTypeProfile.MeasurementLineSpec spec, string? label,
                    List<(OpenTK.Mathematics.Vector3 A, OpenTK.Mathematics.Vector3 B, OpenTK.Mathematics.Vector3 Color, string? Label)> segs)
                    => regions.TryGetValue(spec.RegionRefName, out var girthRegion)
                        ? VM_BodyTypeProfile.AppendGirthTapeSegments(girthRegion, vm.GetShapePositions(girthRegion.ShapeName),
                            spec.GirthAggregate, spec.GirthStep, label, segs)
                        : 0;

                // Same expansion as the live viewer: a MeasurementRatio draws its operands (numerator yellow,
                // denominator cyan), each as it would be drawn on its own.
                var segments = new List<(OpenTK.Mathematics.Vector3 A, OpenTK.Mathematics.Vector3 B, OpenTK.Mathematics.Vector3 Color, string? Label)>();
                var regionTints = new List<(string Region, OpenTK.Mathematics.Vector3? Color)>();
                foreach (var (name, spec) in specs)
                {
                    VM_BodyTypeProfile.AppendMeasurementOverlay(spec, "", allSpecs, Resolve, (_, _, _) => "", AppendGirth,
                        s => VM_BodyTypeProfile.CollectMeasurementRegionNames(s, keyVerts), null, name, segments, regionTints);
                }
                vm.BodyShape().SetMeasurementLines(segments);

                var tintResults = new List<string>();
                var tint = VM_BodyTypeProfile.BuildMeasurementRegionTint(vm, regions, regionTints, tintResults);
                vm.BodyShape().SetMeasurementRegionTint(tint.Triangles, tint.Ranges);

                diag.Summary = $"{specs.Count}/{measurementNames.Count} measurement(s) have line specs; "
                    + $"refs [{string.Join(", ", refResults.Distinct())}]; {segments.Count} segment(s); "
                    + $"regions [{string.Join(", ", tintResults)}]; "
                    + $"shapes [{string.Join(", ", loadedShapes)}]; "
                    + DescribeLineGlState(segments.Count > 0 ? segments[0].A : null);
            }
            catch (Exception ex)
            {
                diag.Summary = $"hook threw after refs [{string.Join(", ", refResults)}]: {ex.GetType().Name}: {ex.Message}";
                throw;
            }
        };
    }

    /// <summary>Diagnostic: the offscreen context's line-relevant GL state (profile / flags, the
    /// aliased line-width range, whether the renderer's 4.5 px line width is accepted), plus the
    /// first segment's endpoint so it can be sanity-checked against the mesh. Render thread only.</summary>
    private static string DescribeLineGlState(OpenTK.Mathematics.Vector3? firstPoint)
    {
        while (OpenTK.Graphics.OpenGL4.GL.GetError() != OpenTK.Graphics.OpenGL4.ErrorCode.NoError) { } // drain stale errors
        OpenTK.Graphics.OpenGL4.GL.GetInteger(OpenTK.Graphics.OpenGL4.GetPName.ContextFlags, out int flags);
        OpenTK.Graphics.OpenGL4.GL.GetInteger((OpenTK.Graphics.OpenGL4.GetPName)0x9126 /* GL_CONTEXT_PROFILE_MASK */, out int profile);
        var range = new float[2];
        OpenTK.Graphics.OpenGL4.GL.GetFloat(OpenTK.Graphics.OpenGL4.GetPName.AliasedLineWidthRange, range);
        OpenTK.Graphics.OpenGL4.GL.LineWidth(4.5f);
        var lineWidthError = OpenTK.Graphics.OpenGL4.GL.GetError();
        OpenTK.Graphics.OpenGL4.GL.LineWidth(1f);
        return $"GL flags=0x{flags:X} profileMask=0x{profile:X} aliasedLineWidth=[{range[0]}, {range[1]}] "
            + $"LineWidth(4.5)->{lineWidthError}; firstPoint={firstPoint?.ToString() ?? "none"}";
    }

    /// <summary>Cancels the in-flight render and stops the pump. Cached images are dropped with the owner.</summary>
    public void Dispose() => _cts.Cancel();
}
