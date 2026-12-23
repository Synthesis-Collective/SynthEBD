using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Reactive.Linq;
using System.Windows.Media;
using System.Windows.Threading;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Cache;
using Mutagen.Bethesda.Skyrim;
using Noggog;
using ReactiveUI;

namespace SynthEBD;

/// <summary>
/// UI editor for <see cref="Settings_OBody.BodyTypeProfiles"/>. Hosts a list of
/// <see cref="VM_BodyTypeProfile"/> rows; the selected profile drives the right-side panels
/// (key vertices, measurements, rules, labeled examples). Owns a dedicated
/// <see cref="VM_CharacterViewer"/> + searchable BodySlide preset picker so the user can
/// author profiles without flipping back to the BodySlides menu.
/// </summary>
public class VM_BodyTypeProfileEditor : VM
{
    public delegate VM_BodyTypeProfileEditor Factory();

    private readonly Logger _logger;

    /// <summary>Monotonic call counter for <see cref="RefreshPreviewAsync"/>. Each invocation
    /// captures its own generation on entry; after the async LoadNpcAsync await, the call
    /// re-checks this field — if a newer call has incremented it in the meantime, the older
    /// call bails before applying the BodySlide deformation. Without this, navigating the
    /// Match Presets list (or anywhere else that sets PreviewWeight + SelectedPreset in
    /// sequence) fires two concurrent RefreshPreviewAsync invocations whose ApplyBodySlide
    /// calls race, producing non-deterministic body shapes on repeat clicks. Field, not
    /// VM property, because it's pure plumbing — never read or set from XAML.</summary>
    private int _refreshPreviewGeneration = 0;
    /// <summary>Logger accessor for child VMs (per-profile) that need to emit messages
    /// through the editor's shared log sink. Internal because VM_BodyTypeProfile is the
    /// only legitimate consumer; making it public would invite misuse from unrelated VMs.</summary>
    internal Logger? Logger => _logger;

    /// <summary>Slider names per body type, for the Rules tab's Slider-condition pickers and the Sliders tab.</summary>
    internal SliderNameCatalog SliderNames { get; }
    private readonly Func<VM_SettingsOBody> _oBodyVM;
    private readonly IEnvironmentStateProvider _environmentProvider;
    private readonly PatcherState _patcherState;
    private readonly SynthEBDPaths _paths;
    private readonly VM_BodyShapeDescriptorSelectionMenu.Factory _filterFactory;
    private readonly InstalledBodyTypeDetector _bodyTypeDetector;
    private readonly BodyTypeSourceMeshes _sourceMeshes;
    private readonly Func<VM_BodySlideCompare> _compareFactory;
    private readonly CharacterPreviewCache _previewCache;

    // Profile currently subscribed for BodyTypeName-change notifications, so the preset
    // dropdown re-filters when the user edits the profile's body-type assignment. Swapped
    // in the SelectedProfile PropertyChanged handler.
    private VM_BodyTypeProfile? _watchedProfile;

    // True when CopyInViewModelFromModel restored last session's selected profile (by saved Id).
    // BeginAutoSelectProfileFromInstalledBody skips in that case so the installed-body detection
    // can't override the profile the user was last working on.
    private bool _restoredLastSessionProfileSelection;

    private void OnWatchedProfilePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(VM_BodyTypeProfile.BodyTypeName))
        {
            RebuildFilteredPresets();
        }
    }

    /// <summary>Makes the private viewers behind the image windows' live tiles.</summary>
    private readonly Func<VM_CharacterViewer> _characterViewerFactory;

    public VM_BodyTypeProfileEditor(
        Logger logger,
        Func<VM_CharacterViewer> characterViewerFactory,
        Func<VM_SettingsOBody> oBodyVM,
        IEnvironmentStateProvider environmentProvider,
        PatcherState patcherState,
        VM_BodyShapeDescriptorSelectionMenu.Factory filterFactory,
        SynthEBDPaths paths,
        InstalledBodyTypeDetector bodyTypeDetector,
        SliderNameCatalog sliderNameCatalog,
        Func<VM_BodySlideCompare> compareFactory,
        CharacterPreviewCache previewCache,
        BodyTypeSourceMeshes sourceMeshes)
    {
        _logger = logger;
        _previewCache = previewCache;
        _oBodyVM = oBodyVM;
        _environmentProvider = environmentProvider;
        _patcherState = patcherState;
        _filterFactory = filterFactory;
        _paths = paths;
        _bodyTypeDetector = bodyTypeDetector;
        _sourceMeshes = sourceMeshes;
        _compareFactory = compareFactory;
        SliderNames = sliderNameCatalog;

        // Slow-handler trace for this editor (only operations >= 100 ms are written): Logs\UiPerf.log.
        if (System.Windows.Application.Current != null && !string.IsNullOrEmpty(paths?.LogFolderPath))
            UiPerfTrace.LogFilePath ??= System.IO.Path.Combine(paths.LogFolderPath, "UiPerf.log");

        // Flush any cache that was renamed in-memory but never re-scanned, so a
        // rename-then-close-without-scan survives. Fires on app exit alongside the settings
        // auto-save (this VM is a DI singleton, so the handler is wired once). Guarded for hosts
        // with no WPF Application (unit tests / headless Synthesis runs).
        if (System.Windows.Application.Current != null)
            System.Windows.Application.Current.Exit += OnApplicationExit;

        _characterViewerFactory = characterViewerFactory;
        CharacterViewer = characterViewerFactory();
        CharacterViewer.Mode = ViewerMode.ReadOnly;
        CharacterViewer.BodyShape().ShowClassifierControls = true;
        // Lock the embedded viewer at default model scale (HeightOverride = 1.0) so the
        // body isn't scaled to the preview NPC's record Height. BoundingBox key vertices
        // are authored in mesh-local coordinates that don't carry through ModelScale, so a
        // non-1 scale would shrink/grow the mesh out from under the stored box AABBs and
        // the resolved vertex would no longer match the anatomical landmark. Override is
        // sticky across NPC loads — once set on the viewer instance it wins over every
        // future NpcBaseHeight pulled from a record. The Assignments viewers leave
        // HeightOverride null so they can still honor per-NPC heights.
        CharacterViewer.HeightOverride = 1.0f;
        CharacterViewer.DisposeWith(this);

        // Compare button on the viewer toolbar, seeded from this editor's right-rail preview.
        CharacterViewer.ShowCompareButton = true;
        CharacterViewer.CompareCommand = BodySlideCompareLauncher.CreateCommand(
            compareFactory,
            () => new BodySlideCompareSeed(
                PreviewGender, PreviewWeight, PreviewNpcOverride,
                SelectedPreset?.AssociatedModel, ExcludeHiddenAndDisabled: true,
                BodyType: SelectedProfile?.BodyTypeName ?? SelectedBodyType),
            logger);

        // ApplyBodySlide may defer to _pendingBodySlide when the scene isn't yet rebuilt
        // (LoadNpcAsync returns before ProcessPendingScene runs on the GL thread). The
        // drain path runs later and calls ApplyBodySlide internally — RefreshPreviewAsync's
        // in-line RefreshMeasurementValues would have already run on an empty scene by then.
        // Subscribing here guarantees a post-deform recompute regardless of path.
        CharacterViewer.BodyShape().BodySlideApplied += () => SelectedProfile?.RefreshMeasurementValues();

        // When the viewer's GL context is swapped out from under it (user navigated off
        // the settings page and returned, which recreates UC_CharacterViewer with a fresh
        // GL context), the viewer has dropped its scene + GL state. Re-issue whatever
        // preview the user last selected so they don't have to click the preset again
        // to see their character.
        CharacterViewer.GlContextReset += () =>
        {
            if (SelectedPreset != null) _ = RefreshPreviewAsync();
        };

        AvailableWeights = new ObservableCollection<int> { 0, 25, 50, 75, 100 };

        // Profiles are no longer added, duplicated, imported or exported here: each body type's profile
        // lives in its active Body Type Rules file, and the OBody Misc menu picks / duplicates files.
        // This menu only creates the profile for a body type whose active file has none yet, or removes it.
        CreateProfileCommand = new RelayCommand(
            canExecute: _ => !string.IsNullOrWhiteSpace(SelectedBodyType) && SelectedProfile == null,
            execute: _ => CreateProfileForSelectedBodyType());

        RemoveProfileCommand = new RelayCommand(
            canExecute: _ => SelectedProfile != null,
            execute: _ => RemoveSelectedProfile());

        ApplyAnnotationsToPresetsCommand = new RelayCommand(
            canExecute: _ => SelectedProfile != null && SelectedProfile.PresetAnnotations.Count > 0,
            execute: _ => ApplyAnnotationsToPresets(SelectedProfile));

        RefreshPresetList = new RelayCommand(
            canExecute: _ => true,
            execute: _ => RebuildAvailablePresets());

        HideAndDisablePresetCommand = new RelayCommand(
            canExecute: _ => true,
            execute: x =>
            {
                switch (x)
                {
                    case VM_PresetScanRow r: HideAndDisablePreset(r.PresetLabel, r.Gender); break;
                    case VM_RuleNodeMatchRow r: HideAndDisablePreset(r.PresetLabel, r.Gender); break;
                }
            });

        ScanAllPresetsCommand = new RelayCommand(
            canExecute: _ => !IsScanning && SelectedProfile != null,
            execute: _ => _ = RunScanAsync());

        CancelScanCommand = new RelayCommand(
            canExecute: _ => IsScanning,
            execute: _ => CancelScan());

        ShowSpreadFromRulesCommand = new RelayCommand(
            canExecute: _ => !IsScanning && GetRuleTreeCategory(SelectedProfile) != null,
            execute: _ => _ = OpenSpreadAsync(GetRuleTreeCategory(SelectedProfile)));

        // A value node opens the flat sample of that value; a Category node opens the Show Spread
        // window in sample mode (one row per value, a random draw in each).
        ShowSampleFromRulesCommand = new RelayCommand(
            canExecute: _ => !IsScanning && SelectedProfile?.SelectedRuleTreeNode is VM_RuleTreeValueNode or VM_RuleTreeCategoryNode,
            execute: _ =>
            {
                switch (SelectedProfile?.SelectedRuleTreeNode)
                {
                    case VM_RuleTreeValueNode v:
                        _ = OpenDescriptorSampleAsync(v.Category, v.Value);
                        break;
                    case VM_RuleTreeCategoryNode c:
                        _ = OpenSpreadAsync(c.Category, sampleMode: true);
                        break;
                }
            });

        ShowSpreadFromMatchPresetsCommand = new RelayCommand(
            canExecute: _ => !IsScanning && SelectedProfile != null && GetMatchPresetsFilterCategory() != null,
            execute: _ => _ = OpenSpreadAsync(GetMatchPresetsFilterCategory()));

        // Purges the on-disk measurement cache snapshot for the active profile's current
        // BodyTypeName. Other snapshots in the same cache file (e.g., a dormant BHUNP
        // snapshot from a previous body-mod experiment) are preserved. Clears the in-memory
        // cache too so a follow-up scan starts fresh.
        PurgeCacheForActiveProfileCommand = new RelayCommand(
            canExecute: _ => SelectedProfile != null && HasCacheForActiveProfile && !IsScanning,
            execute: _ =>
            {
                if (SelectedProfile == null) return;
                bool confirm = MessageWindow.DisplayNotificationYesNo(
                    "Purge Measurement Cache?",
                    "This drops the cached measurements for profile '" + SelectedProfile.Name
                    + "' under body type '" + (SelectedProfile.BodyTypeName ?? "?") + "'.\n\n"
                    + "Other body-type snapshots in this profile's cache file are preserved.\n\n"
                    + "A subsequent scan will rescan from scratch. Continue?");
                if (!confirm) return;
                PurgeMeshSnapshot(SelectedProfile, SelectedProfile.BodyTypeName ?? "");
                RefreshCacheStatusSummary();
            });

        LoadScanResultCommand = new RelayCommand(
            canExecute: x => x is VM_PresetScanRow && !IsScanning,
            execute: x => { if (x is VM_PresetScanRow row) LoadScanResultInViewer(row); });

        // Ctrl+C on the Match Presets tab: copies the currently-selected row's preset+weight
        // identifier ("{Label} ({Weight})") to the clipboard so the user can paste it into
        // notes, rule descriptions, etc. Operates on SelectedMatchRow rather than the
        // viewer's loaded preset so the clipboard reflects exactly the highlighted list row.
        CopySelectedMatchToClipboardCommand = new RelayCommand(
            canExecute: _ => SelectedMatchRow != null,
            execute: _ => CopySelectedMatchToClipboard());

        AnnotationTable = new VM_PresetAnnotationTable(this);
        AnnotationEditor = new VM_PresetAnnotationEditor(this, _filterFactory);
        AnnotationQueue = new VM_AnnotationQueue(this);
        SuggestMeasurements = new VM_SuggestMeasurementsPanel(this);
        SuggestRules = new VM_SuggestRulesPanel(this);
        Sliders = new VM_AutoAnnotationSliders(this, logger, sliderNameCatalog, oBodyVM);
        Sliders.DisposeWith(this);
        // The Sliders tab lists the same presets as the right rail's picker; rebuild once a burst of
        // list changes (a filter keystroke, a gender switch) settles.
        Observable.FromEventPattern<System.Collections.Specialized.NotifyCollectionChangedEventHandler, System.Collections.Specialized.NotifyCollectionChangedEventArgs>(
                h => FilteredPresets.CollectionChanged += h, h => FilteredPresets.CollectionChanged -= h)
            .Throttle(TimeSpan.FromMilliseconds(100), RxApp.MainThreadScheduler)
            .Subscribe(_ => Sliders.RebuildPresetRows())
            .DisposeWith(this);

        BodyShapeViewerExtension.AnyKeyVertexPicked += OnAnyKeyVertexPicked;
        BodyShapeViewerExtension.AnyKeyVertexBoxPicked += OnAnyKeyVertexBoxPicked;
        BodyShapeViewerExtension.AnyRegionBoxPicked += OnAnyRegionBoxPicked;
        BodyShapeViewerExtension.AnyRegionVertexEdited += OnAnyRegionVertexEdited;

        _environmentProvider.WhenAnyValue(x => x.LinkCache)
            .Subscribe(x => lk = x)
            .DisposeWith(this);

        PropertyChanged += (_, args) =>
        {
            switch (args.PropertyName)
            {
                case nameof(PreviewGender):
                    RebuildAvailablePresets();
                    _ = RefreshPreviewAsync();
                    break;
                case nameof(PresetFilterText):
                    RebuildFilteredPresets(applyPresetWeightToken: true);
                    break;
                case nameof(SelectedPreset):
                    Sliders.OnEditorPresetChanged();
                    _ = RefreshPreviewAsync();
                    break;
                case nameof(PreviewWeight):
                    Sliders.OnPreviewWeightChanged();
                    _ = RefreshPreviewAsync();
                    break;
                case nameof(PreviewNpcOverride):
                    _ = RefreshPreviewAsync();
                    break;
                case nameof(SelectedBodyType):
                    if (!_syncingBodyTypeSelection)
                    {
                        _syncingBodyTypeSelection = true;
                        try
                        {
                            SelectedProfile = Profiles.FirstOrDefault(p => string.Equals(p.BodyTypeName, SelectedBodyType, StringComparison.OrdinalIgnoreCase));
                        }
                        finally
                        {
                            _syncingBodyTypeSelection = false;
                        }
                        // Not a sync echo: the user picked this body type.
                        _ = CheckInstalledBodyAsync(notify: true);
                    }
                    RefreshActiveRuleFileLabel();
                    break;
                case nameof(SelectedProfile):
                    if (!_syncingBodyTypeSelection && SelectedProfile != null)
                    {
                        _syncingBodyTypeSelection = true;
                        try
                        {
                            SelectedBodyType = SelectedProfile.BodyTypeName;
                        }
                        finally
                        {
                            _syncingBodyTypeSelection = false;
                        }
                        RefreshActiveRuleFileLabel();
                    }
                    // Swap BodyTypeName-change subscription from the previous profile to the
                    // new one so the preset dropdown re-filters when the user edits the
                    // profile's body-type field, then rebuild now to reflect the new profile.
                    if (_watchedProfile != null)
                        _watchedProfile.PropertyChanged -= OnWatchedProfilePropertyChanged;
                    _watchedProfile = SelectedProfile;
                    if (_watchedProfile != null)
                        _watchedProfile.PropertyChanged += OnWatchedProfilePropertyChanged;
                    // Drop any preview marker the previous profile's selected row may have
                    // left in the viewer — the new profile's SelectedKeyVertex won't fire a
                    // PropertyChanged on profile switch (the value carries over), so without
                    // this the old marker would linger until the user clicked into the new
                    // profile's grid.
                    CharacterViewer?.BodyShape().SetPreviewKeyVertex(null, -1);
                    if (SelectedProfile != null)
                    {
                        SelectedProfile.AttachViewer(CharacterViewer);
                        SelectedProfile.RefreshMeasurementValues();
                    }
                    RebuildFilteredPresets();
                    // Hydrate the in-memory measurement cache from disk on profile select,
                    // so a restart doesn't force a 25k-entry rescan. The disk cache holds one
                    // snapshot per ShapeName (BodyTypeName), so swapping between body-type
                    // profiles loads each profile's own cache without conflict. Per-entry
                    // PresetSliderHash validation still happens at scan-time (when slider
                    // data is in scope), so this load is optimistic — preset updates between
                    // sessions are caught and rescanned then.
                    if (SelectedProfile != null) HydrateMeasurementCacheFromDisk(SelectedProfile);
                    _ = CheckInstalledBodyAsync(notify: false);

                    // Re-validate the (just-hydrated) cache against the current vertex + measurement
                    // definitions so a definition edited and saved since the last scan — e.g. a key
                    // vertex's bounding box — surfaces the stale warning on selection instead of
                    // silently reusing outdated cached values. (Rules are re-derived just below, so
                    // they're always current after a selection.)
                    SelectedProfile?.RevalidateMeasurementCacheFromContents();

                    // Match-Presets tab reflects the newly-selected profile's scan cache.
                    // If the profile already has cached measurements (from any earlier scan
                    // — Match Presets or Label-Then-Suggest, or hydrated from disk just now),
                    // derive the descriptor list from cache + current rules so the table
                    // populates without forcing a re-scan on profile switch.
                    if (SelectedProfile != null && SelectedProfile.MeasurementCache.Count > 0)
                    {
                        SelectedProfile.RebuildScanResultsFromCache(SelectedProfile.DumpToModel(), includeDrafts: true);
                    }
                    // Badge is on when either layer is stale: the measurement cache (needs a real
                    // rescan) or the derived descriptors. RebuildScanResultsFromCache clears the
                    // latter, so without the MeasurementCacheStale term a stale cache would show no
                    // warning on load.
                    ScanCacheStale = SelectedProfile == null
                        || SelectedProfile.MeasurementCacheStale
                        || SelectedProfile.ScanResultsStale;
                    // Selecting a profile that's also stale leaves ScanCacheStale true→true, so the
                    // OnScanCacheStaleChanged hook doesn't fire — refresh the reason explicitly so it
                    // reflects the newly-selected profile rather than the prior one.
                    RefreshScanStaleReason();
                    ScanStatus = SelectedProfile == null
                        ? "No profile selected."
                        : (SelectedProfile.ScanResults.Count == 0 ? "No scan yet." : $"Cached scan: {SelectedProfile.ScanResults.Count} preset-weight combinations.");
                    RefreshCacheStatusSummary();
                    RebuildWeightFilterOptions();
                    RefreshMeasurementValueOptions();
                    RefreshMatchPresetMeasurementOverlay();
                    RefreshMatchingPresets();
                    // Re-derive the Rules-tab matching-presets list for the new profile's
                    // current selected tree node (carries over across profile switches when
                    // the new profile has a same-named node, otherwise clears).
                    SelectedProfile?.RefreshSelectedNodeMatchingPresets();
                    // Wire the per-profile SelectedNodeMatchRow signal so clicking a row in
                    // the Rules tab loads the slice in the viewer. Subscribe on the new
                    // profile, unsubscribe on the prior one to avoid stale handlers.
                    AttachRuleNodeMatchRowHandler(SelectedProfile);
                    break;
                case nameof(SelectedMatchRow):
                    // Arrow-key navigation in the Match Presets list auto-previews each row.
                    if (SelectedMatchRow != null && !IsScanning)
                        LoadScanResultInViewer(SelectedMatchRow);
                    break;
                case nameof(ScoreSortMode):
                    // Mode change re-sorts the existing rows; no descriptor / scan state
                    // change so we skip the full descriptor-filter and weight-filter rebuild
                    // by going through RefreshMatchingPresets, which is cheap enough.
                    // Set IsSimilarityScoreMode / IsMeasurementValueScoreMode here so Fody
                    // fires PropertyChanged on them (XAML visibility for the per-mode
                    // secondary dropdowns binds to those flags); also refresh the per-mode
                    // option lists since their valid values track filter / profile state.
                    IsSimilarityScoreMode = ScoreSortMode.IsSimilarity();
                    IsMeasurementValueScoreMode = ScoreSortMode == MarginScoreMode.MeasurementValue;
                    RefreshSimilarityTargetOptions();
                    RefreshMeasurementValueOptions();
                    RefreshMatchingPresets();
                    break;
                case nameof(SimilarityTarget):
                    // Target change re-sorts when a Similarity sort is active; ignored
                    // otherwise. RefreshMatchingPresets short-circuits when scoringActive
                    // is false, so the no-op path is cheap.
                    if (ScoreSortMode.IsSimilarity()) RefreshMatchingPresets();
                    break;
                case nameof(SelectedMeasurementForSort):
                    // Mirrors the SimilarityTarget branch: re-sort only when the matching
                    // mode is active; otherwise leave MatchingPresets alone.
                    if (ScoreSortMode == MarginScoreMode.MeasurementValue) RefreshMatchingPresets();
                    break;
                case nameof(ShowMatchPresetMeasurements):
                    RefreshMatchPresetMeasurementOverlay();
                    break;
                case nameof(ShowMatchPresetClosestAssignment):
                    // Row tooltips are baked into a closure per refresh, so flipping the
                    // toggle has to restage the rows for the new factory to take. Same
                    // in-memory walk as the name filter — no mesh or GL work.
                    RefreshMatchingPresets();
                    break;
                case nameof(MatchPresetNameFilter):
                    // Re-filter the visible Match Presets rows on every keystroke. Cheap
                    // because RefreshMatchingPresets just re-walks the in-memory
                    // ScanResults dictionary (no mesh work, no GL); the filter is applied
                    // inside the row-staging loop so scoring/sorting only runs over
                    // surviving rows.
                    RefreshMatchingPresets();
                    break;
            }
        };

        // Preset list is populated on first view Loaded (see UC_BodyTypeProfileEditor.xaml.cs):
        // calling _oBodyVM() here would re-enter VM_SettingsOBody's ctor, which depends on
        // this editor, causing a DI stack overflow.
    }

    public ObservableCollection<VM_BodyTypeProfile> Profiles { get; } = new();
    public VM_BodyTypeProfile? SelectedProfile { get; set; }

    /// <summary>Cache-status summary string for the Match Presets tab. Format:
    /// <c>"Cache: &lt;ShapeName&gt; · N entries · last used &lt;date&gt;"</c>. Empty when
    /// no profile is selected or the profile has no cache entries yet.
    /// Refreshed by <see cref="RefreshCacheStatusSummary"/> after hydrate / scan / purge.</summary>
    public string CacheStatusSummary { get; set; } = "";

    /// <summary>True when the selected profile has at least one cached snapshot on disk
    /// (i.e., the cache file exists and contains the active-shape snapshot). Drives the
    /// IsEnabled state of the purge button.</summary>
    public bool HasCacheForActiveProfile { get; set; } = false;

    /// <summary>Body-type names sourced from <see cref="Settings_OBody.BodyTypeRegistry"/> so the per-profile dropdown stays consistent with the registry editor.</summary>
    public ObservableCollection<string> AvailableBodyTypeNames { get; } = new();

    /// <summary>Descriptor signatures available for use in rules/labeled examples. Sourced from <see cref="Settings_OBody.TemplateDescriptors"/>.</summary>
    public ObservableCollection<BodyShapeDescriptor.LabelSignature> AvailableDescriptors { get; } = new();

    /// <summary>Creates an empty measurement profile for <see cref="SelectedBodyType"/> in its active rule
    /// file (creating the file if the body type has none).</summary>
    public RelayCommand CreateProfileCommand { get; }

    /// <summary>Removes the selected body type's measurement profile from its active rule file (the file
    /// keeps its slider rules). Confirms first.</summary>
    public RelayCommand RemoveProfileCommand { get; }

    /// <summary>Writes the selected body type's worklist annotations onto the presets as Manual
    /// descriptors (see <see cref="PresetAnnotationApplier"/>). Bound in the annotation queue panel.</summary>
    public RelayCommand ApplyAnnotationsToPresetsCommand { get; }

    /// <summary>Body type shown in the editor's top picker. Two-way synced with
    /// <see cref="SelectedProfile"/>: picking a body type selects its profile (null when its active
    /// rule file has none, which surfaces the Create button), and selecting a profile programmatically
    /// (installed-body auto-detection) moves the picker.</summary>
    public string? SelectedBodyType { get; set; }

    /// <summary>Display name + file name of the rule file currently active for
    /// <see cref="SelectedBodyType"/>, or a hint when none exists yet.</summary>
    public string ActiveRuleFileLabel { get; set; } = "";

    /// <summary>Why the selected body type can't be worked on properly with the body that wins in the data
    /// folder; empty when they match or it can't be told. Shown as a banner over the whole editor.</summary>
    public string InstalledBodyWarning { get; private set; } = "";
    public bool HasInstalledBodyWarning => InstalledBodyWarning.Length > 0;

    private int _installedBodyCheckGeneration;
    private readonly HashSet<string> _installedBodyPopupShown = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Compares the selected body type with the installed body
    /// (<see cref="BodyTypeSourceMeshes.FindMismatch"/>, off the UI thread) and updates
    /// <see cref="InstalledBodyWarning"/>. With <paramref name="notify"/> a mismatch also pops up a message, once
    /// per body type per session. A newer selection supersedes a check still running.</summary>
    private async System.Threading.Tasks.Task CheckInstalledBodyAsync(bool notify)
    {
        int generation = ++_installedBodyCheckGeneration;
        string bodyType = SelectedBodyType?.Trim() ?? "";
        InstalledBodyWarning = "";
        if (bodyType.Length == 0) return;
        try
        {
            var gender = _patcherState?.OBodySettings?.BodyTypeRegistry?
                .FirstOrDefault(e => e != null && string.Equals(e.Name, bodyType, StringComparison.OrdinalIgnoreCase))?.Gender ?? Gender.Female;
            var shapes = SelectedProfile?.KeyVertices.Select(k => k.ShapeName ?? "").Where(s => s.Length > 0).Distinct().ToList()
                ?? new List<string>();
            var counts = SelectedProfile?.DumpToModel().Fingerprint?.ShapeVertexCounts ?? new Dictionary<string, int>();

            var mismatch = await System.Threading.Tasks.Task.Run(() => _sourceMeshes.FindMismatch(bodyType, gender, counts, shapes));
            if (generation != _installedBodyCheckGeneration || mismatch == null) return;

            InstalledBodyWarning = DescribeInstalledBodyMismatch(bodyType, mismatch);
            _logger?.LogMessage("BodyTypeProfileEditor: " + InstalledBodyWarning);
            if (notify && _installedBodyPopupShown.Add(bodyType))
                MessageWindow.DisplayNotificationOK($"{bodyType} is not the installed body", InstalledBodyWarning);
        }
        catch (Exception ex)
        {
            _logger?.LogError("BodyTypeProfileEditor: could not compare the selected body type with the installed body: "
                + ExceptionLogger.GetExceptionStack(ex));
        }
    }

    internal static string DescribeInstalledBodyMismatch(string bodyType, BodyTypeSourceMeshes.InstalledBodyMismatch mismatch)
    {
        var installed = new List<string>();
        if (mismatch.Worn != null) installed.Add(mismatch.Worn);
        if (mismatch.Ube != null) installed.Add(mismatch.Ube + " (at UBE's own path)");
        return $"You selected {bodyType}, but the body that wins in your load order is {string.Join(" and ", installed)}. "
            + $"Previews show the wrong mesh, measurement lines may not be drawn, and new scans will be wrong or fail. "
            + $"To work on {bodyType}, make its body win in your mod manager and restart SynthEBD, or pick the installed body type.";
    }

    /// <summary>True while the SelectedBodyType ↔ SelectedProfile sync is writing, so the echo is ignored.</summary>
    private bool _syncingBodyTypeSelection;

    /// <summary>Annotations / prefs of body types that currently have no profile VM (no profile in the
    /// active file). Held so they survive a save and re-attach when a profile appears.</summary>
    private readonly Dictionary<string, List<PresetAnnotation>> _detachedAnnotations = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AnnotatorPreferences> _detachedPrefs = new(StringComparer.OrdinalIgnoreCase);
    public RelayCommand RefreshPresetList { get; }
    /// <summary>Row-level "HD" button on the Match Presets and Rules-tab lists; parameter is the row.</summary>
    public RelayCommand HideAndDisablePresetCommand { get; }
    public RelayCommand ScanAllPresetsCommand { get; }

    /// <summary>Opens Show Spread for the Category selected in the Rules-tab tree.</summary>
    public RelayCommand ShowSpreadFromRulesCommand { get; }

    /// <summary>Opens Show Sample for the descriptor value or Category selected in the Rules-tab tree.</summary>
    public RelayCommand ShowSampleFromRulesCommand { get; }

    /// <summary>Opens Show Spread for the one Category the Match Presets descriptor filter is narrowed to.</summary>
    public RelayCommand ShowSpreadFromMatchPresetsCommand { get; }
    public RelayCommand CancelScanCommand { get; }
    public RelayCommand PurgeCacheForActiveProfileCommand { get; }
    public RelayCommand LoadScanResultCommand { get; }
    public RelayCommand CopySelectedMatchToClipboardCommand { get; }

    /// <summary>Dedicated 3D viewer embedded in the editor. Drives both preset preview
    /// and vertex picking so the user does not have to flip over to the BodySlides menu.</summary>
    public VM_CharacterViewer CharacterViewer { get; }

    /// <summary>All presets sourced from <see cref="VM_SettingsOBody.BodySlidesUI"/>, filtered
    /// by <see cref="PreviewGender"/>. Rebuilt on demand via <see cref="RefreshPresetList"/>.</summary>
    public ObservableCollection<VM_BodySlidePlaceHolder> AvailablePresets { get; } = new();

    /// <summary>Substring-filtered view of <see cref="AvailablePresets"/> driven by
    /// <see cref="PresetFilterText"/>. Bound to the searchable picker.</summary>
    public ObservableCollection<VM_BodySlidePlaceHolder> FilteredPresets { get; } = new();

    public ObservableCollection<int> AvailableWeights { get; }

    /// <summary>Descriptor-selector VM bound to the Match Presets tab. Constructed lazily via
    /// <see cref="InitializeDescriptorFilter"/> from <see cref="VM_SettingsOBody"/> (which owns
    /// the <c>DescriptorUI</c> and <c>RaceGroupings</c> that the factory needs). Null until
    /// initialized — the XAML tolerates that by hiding the filter pane.</summary>
    public VM_BodyShapeDescriptorSelectionMenu DescriptorFilter { get; private set; }

    /// <summary>Presets whose cached scan results match the current <see cref="DescriptorFilter"/>
    /// selection, one row per (preset, weight) combination. Populated by
    /// <see cref="RefreshMatchingPresets"/> after a scan completes or the filter selection changes.
    /// Ordered by (Gender, PresetLabel, Weight) so keyboard navigation iterates through each
    /// conforming weight for each preset in a predictable sequence.</summary>
    public ObservableCollection<VM_PresetScanRow> MatchingPresets { get; } = new();

    /// <summary>Weight filter toggles — one per weight slot present in the scan cache. All
    /// selected by default; user unticks weights they don't want to see. Rebuilt after each
    /// scan to reflect whatever weights are actually represented in the cache.</summary>
    public ObservableCollection<VM_WeightFilterOption> WeightFilterOptions { get; } = new();

    /// <summary>Currently-selected row in the Match Presets list. Assigning it auto-loads the
    /// preset at the row's weight, so arrow-key navigation immediately previews each match.</summary>
    public VM_PresetScanRow SelectedMatchRow { get; set; }

    /// <summary>Case-insensitive substring filter applied to <see cref="VM_PresetScanRow.PresetLabel"/>
    /// in the Match Presets list, layered ON TOP of the existing descriptor filter, weight
    /// filter, and sort. Empty string disables the filter (shows every row that survived the
    /// other filters). Changes route through <see cref="RefreshMatchingPresets"/> on every
    /// keystroke via the editor's PropertyChanged switch — typing is cheap because the same
    /// in-memory ScanResults dictionary is re-scanned each time.</summary>
    public string MatchPresetNameFilter { get; set; } = "";

    /// <summary>Human-readable status string for the Match Presets tab — "Scanning 23/84: X"
    /// during a run, summary counts after, or a "results stale" nudge when a rule/measurement/
    /// key-vertex edit invalidated the cache.</summary>
    public string ScanStatus { get; set; } = "No scan yet.";

    /// <summary>True while a scan is running; button state + spinner visibility bind to this.</summary>
    public bool IsScanning { get; set; }

    /// <summary>0..100 progress for the progress bar.</summary>
    public int ScanProgressPercent { get; set; }

    /// <summary>True when the cached scan results are out of date (an edit happened after the
    /// last scan). Prompts the user to re-scan before trusting the filter output.</summary>
    public bool ScanCacheStale { get; set; }

    /// <summary>Detail naming which part of the cache fingerprint drifted — e.g.
    /// "measurement 'Waist' changed" or "scoring rules changed". Empty when nothing is stale.
    /// Recomputed by <see cref="RefreshScanStaleReason"/> from the selected profile whenever
    /// <see cref="ScanCacheStale"/> flips (the <c>OnScanCacheStaleChanged</c> Fody hook) or a
    /// further edit re-derives the stale state while it is already set.</summary>
    public string ScanStaleReason { get; set; } = "";

    /// <summary>The full stale-badge text bound by the Match Presets toolbar. Folds
    /// <see cref="ScanStaleReason"/> into the "re-scan recommended" nudge so a glance tells the
    /// user not just <i>that</i> the cache is stale but <i>which</i> definition made it so.</summary>
    public string ScanStaleMessage { get; set; } = "(results stale — re-scan recommended)";

    /// <summary>Recomputes <see cref="ScanStaleReason"/> / <see cref="ScanStaleMessage"/> from the
    /// selected profile's stale state. Clears them when nothing is stale or no profile is selected.</summary>
    private void RefreshScanStaleReason()
    {
        var reason = ScanCacheStale && SelectedProfile != null
            ? SelectedProfile.DescribeStaleReason()
            : "";
        ScanStaleReason = reason;
        ScanStaleMessage = string.IsNullOrEmpty(reason)
            ? "(results stale — re-scan recommended)"
            : $"(results stale: {reason} — re-scan recommended)";
    }

    /// <summary>Fody hook: refresh the stale-reason detail whenever the badge toggles.</summary>
    private void OnScanCacheStaleChanged() => RefreshScanStaleReason();

    /// <summary>Toggle on the Match Presets tab. When enabled, <see cref="RunScanAsync"/>
    /// emits structured diagnostic lines (target count, viewer/key-vertex/fingerprint shape
    /// comparison, first-iteration measurement snapshot, first-vs-last identity check, and
    /// summary) to help diagnose "scan returns zero matches" issues. Off by default so the
    /// Status Log isn't noisy during normal use.</summary>
    public bool VerboseScan { get; set; }

    /// <summary>Toggle on the Match Presets tab. Off (default): <see cref="RunScanAsync"/> measures presets
    /// headless (<see cref="HeadlessMeasurementScan"/>) -- in parallel, off the UI thread, without moving the
    /// viewer. On: every preset is applied to the viewer as it is measured, so the scan can be watched; much
    /// slower. Both store the same values (up to float rounding).</summary>
    public bool WatchScanLive { get; set; }

    /// <summary>When exactly one descriptor value is selected in <see cref="DescriptorFilter"/>,
    /// re-sorts <see cref="MatchingPresets"/> by how well each preset clears the matching
    /// rule's thresholds. <see cref="MarginScoreMode.Off"/> keeps the default
    /// (Gender, PresetLabel, Weight) order. The two enabled modes differ only in how the raw
    /// (value − threshold) margin is normalized; both pick the OR-group with the most slack
    /// and use that group's tightest condition (min margin) as the row's score. Ignored when
    /// zero or 2+ descriptors are selected — the default order applies because there's no
    /// single rule to score against.</summary>
    public MarginScoreMode ScoreSortMode { get; set; } = MarginScoreMode.Off;

    /// <summary>Pretty labels for the score-mode ComboBox so the enum names don't leak to
    /// the UI. Order matches <see cref="MarginScoreMode"/>'s declaration so SelectedIndex
    /// round-trips against the enum value cleanly.</summary>
    public IReadOnlyList<MarginScoreOption> ScoreSortModeOptions { get; } = new[]
    {
        new MarginScoreOption(MarginScoreMode.Off, "Default order"),
        new MarginScoreOption(MarginScoreMode.StdDevNormalized, "Match strength: σ-normalized margin"),
        new MarginScoreOption(MarginScoreMode.PercentOfThreshold, "Match strength: % of threshold"),
        new MarginScoreOption(MarginScoreMode.SimilarityToStdDevNormalized, "Similarity to: σ-normalized margin"),
        new MarginScoreOption(MarginScoreMode.SimilarityToPercentOfThreshold, "Similarity to: % of threshold"),
        new MarginScoreOption(MarginScoreMode.MeasurementValue, "Measurement: value (largest first)"),
    };

    /// <summary>Whether the current <see cref="ScoreSortMode"/> is one of the Similarity
    /// variants. XAML bindings consult this to show/hide the target-value picker.
    /// Kept as an auto-property (rather than a computed getter) so Fody's PropertyChanged
    /// weaver fires the notification when the ScoreSortMode handler reassigns it — an
    /// extension-method-based computed getter wouldn't be detected as dependent.</summary>
    public bool IsSimilarityScoreMode { get; private set; }

    /// <summary>Sibling values available as the comparison target for the Similarity sort
    /// modes. Populated from the filter's currently-selected category: every value with at
    /// least one rule in that category, *excluding* the filter's own selected value
    /// (comparing a descriptor to itself collapses to the existing Match-strength sort).
    /// Empty when no filter is selected or 2+ values are selected — same activation guard
    /// as the existing scoring path.</summary>
    public ObservableCollection<string> SimilarityTargetOptions { get; } = new();

    /// <summary>Currently-selected comparison target (a descriptor value in the same category
    /// as the filter selection). Null when nothing's picked yet or when the previous pick
    /// became invalid after a filter change. Drives which rule the Similarity score modes
    /// project each row onto.</summary>
    public string? SimilarityTarget { get; set; }

    /// <summary>Whether the current <see cref="ScoreSortMode"/> is
    /// <see cref="MarginScoreMode.MeasurementValue"/>. XAML bindings consult this to show/hide
    /// the per-measurement picker. Same Fody-friendly auto-property pattern as
    /// <see cref="IsSimilarityScoreMode"/>.</summary>
    public bool IsMeasurementValueScoreMode { get; private set; }

    /// <summary>Measurement names available for the MeasurementValue sort mode. Populated from
    /// the active profile's <see cref="VM_BodyTypeProfile.Measurements"/> collection
    /// (distinct, ordinal-sorted). Empty when no profile is selected. Drives the secondary
    /// dropdown that appears when ScoreSortMode is MeasurementValue.</summary>
    public ObservableCollection<string> MeasurementValueOptions { get; } = new();

    /// <summary>Name of the measurement chosen as the value-sort target. Null when nothing's
    /// picked yet or when the previous pick became invalid after a profile / measurements
    /// edit. Each row's <see cref="VM_PresetScanRow.Score"/> is set to the cached value of
    /// this measurement for that row's (preset, weight), with the rows sorted descending.</summary>
    public string? SelectedMeasurementForSort { get; set; }

    /// <summary>"Show Measurements" toggle on the Match Presets tab. When on, every measurement
    /// referenced by any rule whose descriptor is currently checked in
    /// <see cref="DescriptorFilter"/> is pushed into the viewer's measurement-line overlay
    /// (via the same channel the Measurements grid's multi-selection uses). Replaces the
    /// user's manual Measurements-grid selection while active; unchecking restores the
    /// fallback to <see cref="VM_BodyTypeProfile.SelectedMeasurement"/>. Refreshed when the
    /// filter selection or active profile changes.</summary>
    public bool ShowMatchPresetMeasurements { get; set; }

    /// <summary>"Show Closest Assignment" toggle on the Match Presets tab. When on, each row's
    /// tooltip adds a "next closest" line under every assigned descriptor: the runner-up value
    /// in that Category and the margin gap to it. Off by default because the runner-up costs a
    /// score for every rival value in every Category the row holds, where the assignment list
    /// alone costs one score per assigned value.</summary>
    public bool ShowMatchPresetClosestAssignment { get; set; }

    public string PresetFilterText { get; set; } = "";
    public VM_BodySlidePlaceHolder? SelectedPreset { get; set; }
    public Gender PreviewGender { get; set; } = Gender.Female;
    public int PreviewWeight { get; set; } = 50;

    /// <summary>Optional NPC override. When null, the configured per-weight preview NPC is used
    /// (same policy as <see cref="VM_BodySlideSetting.RefreshPreview"/>).</summary>
    public FormKey PreviewNpcOverride { get; set; } = FormKey.Null;

    /// <summary>Exposed for the NPC picker's scoped-types filter.</summary>
    public IEnumerable<Type> NPCPickerFormKeys { get; } = typeof(INpcGetter).AsEnumerable();

    /// <summary>Current environment link cache; bound by the NPC picker's LinkCache. Public
    /// so the XAML FormKeyPicker can resolve candidate NPC records.</summary>
    public ILinkCache? lk { get; private set; }

    public override void Dispose()
    {
        BodyShapeViewerExtension.AnyKeyVertexPicked -= OnAnyKeyVertexPicked;
        BodyShapeViewerExtension.AnyKeyVertexBoxPicked -= OnAnyKeyVertexBoxPicked;
        BodyShapeViewerExtension.AnyRegionBoxPicked -= OnAnyRegionBoxPicked;
        BodyShapeViewerExtension.AnyRegionVertexEdited -= OnAnyRegionVertexEdited;
        base.Dispose();
    }

    /// <summary>Re-syncs <see cref="AvailableDescriptors"/> from the live
    /// <c>DescriptorUI</c> state on the parent <see cref="VM_SettingsOBody"/>. Called when
    /// the Rules tab becomes visible so descriptors added in OBody Misc Settings →
    /// Descriptors (which only writes back to <c>Settings_OBody.TemplateDescriptors</c> on
    /// save) are picked up here without forcing a save round-trip.
    /// <para>
    /// Performs an additive/subtractive diff so downstream subscribers (each profile's
    /// <see cref="VM_BodyTypeProfile.RebuildRuleTree"/>) fire at most once per actually-
    /// changed (Category, Value) — wholesale Clear+AddAll would emit one rebuild per item.
    /// </para></summary>
    public void RefreshAvailableDescriptorsFromLiveSettings()
    {
        SelectedProfile?.RebuildAvailableSliderNames();
        var oBody = _oBodyVM?.Invoke();
        if (oBody?.DescriptorUI == null) return;

        // DumpToViewModels round-trips through the model type so we get the same shape
        // CopyInViewModelFromModel originally read at startup — no risk of de-syncing with
        // whatever the model-side considers the canonical form.
        var live = oBody.DescriptorUI.DumpToViewModels();
        if (live == null) return;

        var liveKeys = new HashSet<(string Cat, string Val)>();
        foreach (var d in live.Flatten())
        {
            if (d?.ID == null) continue;
            var cat = d.ID.Category ?? "";
            var val = d.ID.Value ?? "";
            if (string.IsNullOrEmpty(cat) || string.IsNullOrEmpty(val)) continue;
            liveKeys.Add((cat, val));
        }

        // Remove first so additions only see the post-removal state — gives the smallest
        // possible set of CollectionChanged events to the tree-rebuild subscribers.
        for (int i = AvailableDescriptors.Count - 1; i >= 0; i--)
        {
            var d = AvailableDescriptors[i];
            (string Cat, string Val) key = (d?.Category ?? "", d?.Value ?? "");
            if (!liveKeys.Contains(key))
            {
                AvailableDescriptors.RemoveAt(i);
            }
        }

        var existing = new HashSet<(string Cat, string Val)>();
        foreach (var d in AvailableDescriptors)
        {
            existing.Add((d?.Category ?? "", d?.Value ?? ""));
        }
        foreach (var key in liveKeys)
        {
            if (!existing.Contains(key))
            {
                AvailableDescriptors.Add(new BodyShapeDescriptor.LabelSignature
                {
                    Category = key.Cat,
                    Value = key.Val,
                });
            }
        }
    }

    /// <summary>Re-derives every piece of editor state that depends on OTHER menus' live edits,
    /// called by the view each time the editor enters the visual tree (menu navigation into Body
    /// Type Profiles). The classifier's external-descriptor seeds read the presets' manual
    /// annotations — edited in the BodySlides menu with no notification channel into this one —
    /// so returning to this menu re-syncs the descriptor catalog, re-derives
    /// the cached scan results against a fresh seed context, and refreshes the live preview pane's
    /// matches + per-condition badges. Guards mirror <see cref="OnAutoRebuildScanResultsTick"/>:
    /// no rebuild mid-scan, on an invalidated measurement cache (the numbers themselves are stale —
    /// only a real scan fixes that), or when there is nothing cached to re-derive.</summary>
    public void RefreshCrossMenuStateOnShow()
    {
        RefreshAvailableDescriptorsFromLiveSettings();

        var profile = SelectedProfile;
        if (profile == null) return;

        try
        {
            if (!IsScanning && !profile.MeasurementCacheStale && profile.MeasurementCache.Count > 0)
            {
                profile.RebuildScanResultsFromCache(profile.DumpToModel(), includeDrafts: true);
                RefreshMatchingPresets();
                profile.RefreshSelectedNodeMatchingPresets();
            }

            // Preview matches + condition readouts re-seed from the live slider rules even when
            // the scan cache couldn't be rebuilt — LiveValues persist on the measurement VMs, so
            // this is a pure rule pass, no mesh work.
            profile.RefreshPreviewDescriptors();
        }
        catch (Exception ex)
        {
            _logger?.LogError("BodyTypeProfile cross-menu refresh failed: " + ExceptionLogger.GetExceptionStack(ex));
        }
    }

    public void CopyInViewModelFromModel(Settings_OBody model)
    {
        foreach (var oldProfile in Profiles) { oldProfile.Dispose(); }
        Profiles.Clear();
        AvailableBodyTypeNames.Clear();
        AvailableDescriptors.Clear();
        _detachedAnnotations.Clear();
        _detachedPrefs.Clear();

        if (model == null) return;

        if (model.BodyTypeRegistry != null)
        {
            foreach (var entry in model.BodyTypeRegistry)
            {
                if (entry == null || string.IsNullOrWhiteSpace(entry.Name)) continue;
                if (!AvailableBodyTypeNames.Contains(entry.Name)) AvailableBodyTypeNames.Add(entry.Name);
            }
        }

        if (model.TemplateDescriptors != null)
        {
            foreach (var d in model.TemplateDescriptors.Flatten())
            {
                if (d?.ID == null) continue;
                AvailableDescriptors.Add(new BodyShapeDescriptor.LabelSignature { Category = d.ID.Category, Value = d.ID.Value });
            }
        }

        // The user's annotations and annotator prefs persist in OBodySettings keyed by body type (not in
        // the shareable rule files). Park them all as detached first; each profile then claims its own.
        foreach (var pa in model.PresetAnnotations ?? new List<PresetAnnotation>())
        {
            if (pa == null) continue;
            var bodyType = pa.BodyTypeName ?? "";
            if (!_detachedAnnotations.TryGetValue(bodyType, out var list))
            {
                list = new List<PresetAnnotation>();
                _detachedAnnotations[bodyType] = list;
            }
            list.Add(pa);
        }
        foreach (var kv in model.AnnotatorPrefsByBodyType ?? new Dictionary<string, AnnotatorPreferences>())
        {
            if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value != null) _detachedPrefs[kv.Key] = kv.Value;
        }

        // BodyTypeProfiles holds the active rule file's profile for each body type (one per body type).
        if (model.BodyTypeProfiles != null)
        {
            foreach (var p in model.BodyTypeProfiles)
            {
                if (p == null) continue;
                AttachPersonalState(p);
                Profiles.Add(new VM_BodyTypeProfile(p, this));
                if (!string.IsNullOrWhiteSpace(p.BodyTypeName) && !AvailableBodyTypeNames.Contains(p.BodyTypeName))
                {
                    AvailableBodyTypeNames.Add(p.BodyTypeName);
                }
            }
        }

        // Reopen on the body type the user was last working on; fall back to the first profile when
        // nothing was saved or that body type is gone. A successful restore also suppresses
        // BeginAutoSelectProfileFromInstalledBody so the remembered choice isn't clobbered.
        ThumbnailResolutionScale = SpreadThumbnailRenderer.ClampResolutionScale(model.ThumbnailResolutionScale);

        var savedBodyType = model.LastSelectedMeasurementBodyType;
        var restored = savedBodyType.IsNullOrWhitespace()
            ? null
            : AvailableBodyTypeNames.FirstOrDefault(x => string.Equals(x, savedBodyType, StringComparison.OrdinalIgnoreCase));
        _restoredLastSessionProfileSelection = restored != null;
        var targetBodyType = restored ?? Profiles.FirstOrDefault()?.BodyTypeName ?? AvailableBodyTypeNames.FirstOrDefault();

        // Assign both sides explicitly rather than relying on the SelectedBodyType -> SelectedProfile sync:
        // on a reload the body type is often unchanged, so no change notification would fire and
        // SelectedProfile would keep pointing at a VM that Profiles.Clear() just dropped. A fresh profile
        // VM is always a new reference, so the SelectedProfile handler (viewer, caches, scan state) runs.
        _syncingBodyTypeSelection = true;
        try
        {
            SelectedBodyType = targetBodyType;
            SelectedProfile = Profiles.FirstOrDefault(p => string.Equals(p.BodyTypeName, targetBodyType, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            _syncingBodyTypeSelection = false;
        }
        RefreshActiveRuleFileLabel();
        _ = CheckInstalledBodyAsync(notify: false); // also covers a body type with no profile
    }

    public void DumpViewModelToModel(Settings_OBody model)
    {
        if (model == null) return;
        model.BodyTypeProfiles = new List<BodyTypeProfile>();
        model.PresetAnnotations = new List<PresetAnnotation>();
        model.AnnotatorPrefsByBodyType = new Dictionary<string, AnnotatorPreferences>(StringComparer.OrdinalIgnoreCase);

        foreach (var vm in Profiles)
        {
            var profileModel = vm.DumpToModel();
            model.BodyTypeProfiles.Add(profileModel);

            // Split the personal state back out of the profile. Annotations created during the session
            // (queue / annotation table) don't know their body type yet -- stamp it here.
            foreach (var pa in profileModel.PresetAnnotations ?? new List<PresetAnnotation>())
            {
                if (pa == null) continue;
                pa.BodyTypeName = profileModel.BodyTypeName;
                model.PresetAnnotations.Add(pa);
            }
            if (!string.IsNullOrWhiteSpace(profileModel.BodyTypeName) && profileModel.AnnotatorPrefs != null)
            {
                model.AnnotatorPrefsByBodyType[profileModel.BodyTypeName] = profileModel.AnnotatorPrefs;
            }
        }

        foreach (var kv in _detachedAnnotations)
        {
            foreach (var pa in kv.Value)
            {
                if (pa == null) continue;
                pa.BodyTypeName = kv.Key;
                model.PresetAnnotations.Add(pa);
            }
        }
        foreach (var kv in _detachedPrefs)
        {
            if (!model.AnnotatorPrefsByBodyType.ContainsKey(kv.Key)) model.AnnotatorPrefsByBodyType[kv.Key] = kv.Value;
        }

        model.LastSelectedMeasurementBodyType = SelectedBodyType ?? "";
        model.ThumbnailResolutionScale = ThumbnailResolutionScale;
    }

    /// <summary>Render-resolution multiplier shared by the Show Spread / Panel / Show Sample windows
    /// (see <see cref="Settings_OBody.ThumbnailResolutionScale"/>). Each window reads it on open and
    /// writes it back when its Resolution picker changes.</summary>
    internal int ThumbnailResolutionScale { get; set; } = SpreadThumbnailRenderer.DefaultResolutionScale;

    /// <summary>Moves the detached annotations / prefs of <paramref name="profile"/>'s body type onto it.</summary>
    private void AttachPersonalState(BodyTypeProfile profile)
    {
        var bodyType = profile.BodyTypeName ?? "";
        profile.PresetAnnotations = _detachedAnnotations.TryGetValue(bodyType, out var annotations)
            ? annotations
            : new List<PresetAnnotation>();
        _detachedAnnotations.Remove(bodyType);

        profile.AnnotatorPrefs = _detachedPrefs.TryGetValue(bodyType, out var prefs)
            ? prefs
            : new AnnotatorPreferences();
        _detachedPrefs.Remove(bodyType);
    }

    /// <summary>Parks <paramref name="vm"/>'s annotations / prefs as detached before the VM is dropped,
    /// so removing or swapping a profile never loses the user's verdicts.</summary>
    private void DetachPersonalState(VM_BodyTypeProfile vm)
    {
        var model = vm.DumpToModel();
        var bodyType = model.BodyTypeName ?? "";
        _detachedAnnotations[bodyType] = model.PresetAnnotations ?? new List<PresetAnnotation>();
        _detachedPrefs[bodyType] = model.AnnotatorPrefs ?? new AnnotatorPreferences();
    }

    /// <summary>Current state of <paramref name="bodyType"/>'s profile as a model with the personal state
    /// stripped (what belongs in a rule file), or null when the body type has no profile. Used to flush
    /// edits into the outgoing file before a Misc-menu file switch.</summary>
    public BodyTypeProfile? DumpProfileForRuleFile(string bodyType)
    {
        var vm = Profiles.FirstOrDefault(p => string.Equals(p.BodyTypeName, bodyType, StringComparison.OrdinalIgnoreCase));
        if (vm == null) return null;
        var model = vm.DumpToModel();
        model.PresetAnnotations = new List<PresetAnnotation>();
        model.AnnotatorPrefs = new AnnotatorPreferences();
        return model;
    }

    /// <summary>Lookup into <paramref name="bodyType"/>'s in-memory measurement cache for
    /// <see cref="AutoAnnotationService"/>, or null when that profile has nothing cached in memory
    /// (the service then reads the cache file). Entries are converted per lookup, so the cache is never copied.</summary>
    public Func<(string PresetLabel, Gender Gender, int Weight), AutoAnnotationService.SlotMeasurements?>? GetLiveMeasurementLookup(string bodyType)
    {
        var vm = Profiles.FirstOrDefault(p => string.Equals(p.BodyTypeName, bodyType, StringComparison.OrdinalIgnoreCase));
        if (vm == null || vm.MeasurementCache.Count == 0) return null;
        var cache = vm.MeasurementCache;
        return key =>
        {
            if (!cache.TryGetValue(key, out var entry) || entry == null) return null;
            var slot = new AutoAnnotationService.SlotMeasurements { PresetSliderHash = entry.PresetSliderHash ?? "" };
            foreach (var (name, value) in entry.Measurements)
            {
                slot.Known.Add(name);
                if (value.HasValue) slot.Values[name] = value.Value;
            }
            return slot;
        };
    }

    /// <summary>
    /// Swaps the profile shown for <paramref name="bodyType"/> for <paramref name="newProfile"/> (null =
    /// the body type has no profile). Called when the Misc menu switches the body type's active rule file,
    /// and by Create / Remove. The user's annotations and prefs for the body type carry over to the new
    /// profile. If the body type was selected, the selection follows the swap so the viewer, caches and
    /// scan results rewire through the normal SelectedProfile path.
    /// </summary>
    public VM_BodyTypeProfile? ReplaceProfileForBodyType(string bodyType, BodyTypeProfile? newProfile)
    {
        bool bodyTypeSelected = string.Equals(SelectedBodyType, bodyType, StringComparison.OrdinalIgnoreCase);

        var existing = Profiles.FirstOrDefault(p => string.Equals(p.BodyTypeName, bodyType, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            if (ReferenceEquals(SelectedProfile, existing))
            {
                _syncingBodyTypeSelection = true;
                try { SelectedProfile = null; }
                finally { _syncingBodyTypeSelection = false; }
            }
            DetachPersonalState(existing);
            Profiles.Remove(existing);
            existing.Dispose();
        }

        VM_BodyTypeProfile? vm = null;
        if (newProfile != null)
        {
            newProfile.BodyTypeName = bodyType;
            AttachPersonalState(newProfile);
            vm = new VM_BodyTypeProfile(newProfile, this);
            Profiles.Add(vm);
            if (!AvailableBodyTypeNames.Contains(bodyType, StringComparer.OrdinalIgnoreCase)) AvailableBodyTypeNames.Add(bodyType);
        }

        if (bodyTypeSelected)
        {
            _syncingBodyTypeSelection = true;
            try { SelectedProfile = vm; }
            finally { _syncingBodyTypeSelection = false; }
        }
        RefreshActiveRuleFileLabel();
        return vm;
    }

    private void CreateProfileForSelectedBodyType()
    {
        var bodyType = SelectedBodyType;
        if (string.IsNullOrWhiteSpace(bodyType)) return;
        // Make sure the body type has an active rule file for the profile to live in.
        _oBodyVM()?.MiscUI?.EnsureRuleFileForBodyType(bodyType);
        var created = new BodyTypeProfile { Name = bodyType, BodyTypeName = bodyType };
        // No body loaded yet: the profile's first scan captures the anchors instead.
        if (CharacterViewer is { } viewer) created.BaseMeshAnchors = CaptureBaseMeshAnchors(viewer, created);
        ReplaceProfileForBodyType(bodyType, created);
        _logger?.LogMessage("BodyTypeProfileEditor: created a measurement profile for body type '" + bodyType + "'.");
    }

    /// <summary>How a scan should continue after <see cref="ValidateBaseMeshForScan"/>.</summary>
    internal enum BaseMeshScanDecision
    {
        /// <summary>The loaded body is the profile's reference body (or just became its first one).</summary>
        Proceed,
        /// <summary>The user accepted a different body: the cache was emptied, so every slice needs measuring.</summary>
        ProceedCacheCleared,
        /// <summary>The user declined to scan this body.</summary>
        Cancelled,
    }

    /// <summary>Hidden reference points for the body currently loaded in <paramref name="viewer"/>.</summary>
    private static List<BaseMeshAnchor> CaptureBaseMeshAnchors(VM_CharacterViewer viewer, BodyTypeProfile profileModel)
    {
        var body = viewer.BodyShape();
        var shape = BaseMeshAnchorCheck.ChooseShape(viewer.GetCurrentShapeVertexCounts(), profileModel,
            name => body.GetZeroedShapePositions(name, 0) != null);
        return BaseMeshAnchorCheck.Capture(shape, body.GetZeroedShapePositions);
    }

    /// <summary>Runs before a scan measures anything: confirms the loaded body is the one this profile's cached
    /// measurements were taken on. A profile with no anchors yet adopts the loaded body. On a mismatch the user
    /// either cancels or accepts the new body, which replaces the anchors and discards the cache, because values
    /// measured on two different bodies cannot be compared.</summary>
    internal BaseMeshScanDecision ValidateBaseMeshForScan(VM_BodyTypeProfile profile, VM_CharacterViewer viewer, BodyTypeProfile profileModel)
    {
        var loaded = CaptureBaseMeshAnchors(viewer, profileModel);
        if (loaded.Count == 0) return BaseMeshScanDecision.Proceed; // no deformable body to compare

        if (profile.BaseMeshAnchors.Count == 0)
        {
            profile.BaseMeshAnchors = loaded;
            _logger?.LogMessage($"BodyTypeProfile scan: captured base mesh reference points for '{profile.Name}' from shape '{loaded[0].ShapeName}'.");
            return BaseMeshScanDecision.Proceed;
        }

        var check = BaseMeshAnchorCheck.Compare(profile.BaseMeshAnchors, viewer.BodyShape().GetZeroedShapePositions);
        if (check.Matches) return BaseMeshScanDecision.Proceed;

        _logger?.LogMessage($"BodyTypeProfile scan: base mesh mismatch for '{profile.Name}': {check.MovedCount} of {check.CheckedCount} "
            + $"reference points moved (largest offset {check.MaxOffset:F3}).");
        bool accept = MessageWindow.DisplayNotificationYesNo(
            "Different Body Detected",
            $"The body loaded for '{profile.Name}' does not match the body this profile was scanned on: "
            + $"{check.MovedCount} of {check.CheckedCount} reference points moved, by up to {check.MaxOffset:F2} units."
            + Environment.NewLine + Environment.NewLine
            + "This usually means the Zeroed Sliders body is not winning the file conflict in your mod manager."
            + Environment.NewLine + Environment.NewLine
            + "Yes: use this body from now on. All cached measurements for this profile are discarded and measured again on it."
            + Environment.NewLine + Environment.NewLine
            + "No: cancel the scan so you can fix the conflict.");
        if (!accept) return BaseMeshScanDecision.Cancelled;

        profile.BaseMeshAnchors = loaded;
        profile.MeasurementCache.Clear();
        profile.LoadedBodyMeshHash = "";
        profile.MeasurementCacheStale = true;
        profile.ClearMeasurementCacheBaseline();
        _logger?.LogMessage($"BodyTypeProfile scan: accepted a new base mesh for '{profile.Name}'; its measurement cache was cleared.");
        return BaseMeshScanDecision.ProceedCacheCleared;
    }

    private void RemoveSelectedProfile()
    {
        var profile = SelectedProfile;
        if (profile == null) return;
        if (!MessageWindow.DisplayNotificationYesNo("Remove Auto-Annotation Profile?",
                "This removes the Auto-Annotation profile (key vertices, regions, measurements and rules) for body type '"
                + profile.BodyTypeName + "' from its active rule file (" + ActiveRuleFileLabel + ").\n\n"
                + "Your worklist annotations are kept. The file is rewritten on the next save. Continue?"))
        {
            return;
        }
        ReplaceProfileForBodyType(profile.BodyTypeName, null);
        _logger?.LogMessage("BodyTypeProfileEditor: removed the measurement profile for body type '" + profile.BodyTypeName + "'.");
    }

    /// <summary>Refreshes <see cref="ActiveRuleFileLabel"/> from the Misc menu's current selection.</summary>
    public void RefreshActiveRuleFileLabel()
    {
        var bodyType = SelectedBodyType;
        if (string.IsNullOrWhiteSpace(bodyType))
        {
            ActiveRuleFileLabel = "";
            return;
        }
        var active = _miscSettingsAccessor?.Invoke()?.GetActiveRuleFile(bodyType);
        ActiveRuleFileLabel = active == null
            ? "none yet -- created on save"
            : active.Name + " (" + (string.IsNullOrEmpty(active.FileName) ? "unsaved" : active.FileName) + ")";
    }

    /// <summary>Resolves the Misc menu lazily. Set by <see cref="VM_SettingsOBody"/> once construction is
    /// finished: resolving VM_SettingsOBody from inside this editor's own construction / early hydration
    /// would re-enter Autofac (the same trap the preset list avoids -- see the end of the ctor).</summary>
    internal Func<VM_OBodyMiscSettings?>? _miscSettingsAccessor;

    /// <summary>
    /// Non-blocking startup helper: detects the player's installed default body by surveying the
    /// vanilla body NIF topology (no rendering), then auto-selects the <see cref="BodyTypeProfile"/>
    /// whose captured fingerprint matches. The female body wins the single selection; the male body
    /// is a fallback. Only replaces the load-time <c>FirstOrDefault</c> default — if the user clicks
    /// a different profile while the background survey runs, that choice is preserved, and when
    /// load restored last session's selected profile the survey is skipped entirely. Runs only when
    /// BodyShape assignment is set to BodySlide (OBody / AutoBody). Best-effort: never throws.
    /// </summary>
    public void BeginAutoSelectProfileFromInstalledBody()
    {
        var mode = _patcherState?.GeneralSettings?.BodySelectionMode;
        _logger?.LogMessage($"InstalledBodyTypeDetector: auto-select entry — BodySelectionMode={mode}, detector={(_bodyTypeDetector != null ? "ok" : "null")}, profiles={Profiles.Count}.");

        if (mode != BodyShapeSelectionMode.BodySlide)
        {
            _logger?.LogMessage($"InstalledBodyTypeDetector: skipped — 'Apply Body Shapes via' is {mode}, not BodySlide. Set it to BodySlide to enable auto-selection.");
            return;
        }
        if (_restoredLastSessionProfileSelection)
        {
            _logger?.LogMessage($"InstalledBodyTypeDetector: skipped — reopened on last session's selected profile '{SelectedProfile?.Name ?? "?"}'.");
            return;
        }
        if (_bodyTypeDetector == null || Profiles.Count == 0)
        {
            _logger?.LogMessage("InstalledBodyTypeDetector: skipped — no detector or no profiles to choose from.");
            return;
        }

        // Snapshot UI state on the calling (UI) thread; the background task touches no VM state.
        var startupSelection = SelectedProfile;
        var models = Profiles.Select(p => p.DumpToModel()).ToList();

        // Log what each profile claims as its captured fingerprint — an empty per-shape
        // fingerprint can never produce a topology match, which is the usual cause of a no-match.
        foreach (var m in models)
        {
            int shapeCount = m.Fingerprint?.ShapeVertexCounts?.Count ?? 0;
            _logger?.LogMessage($"InstalledBodyTypeDetector: profile '{m.Name}' (BodyType='{m.BodyTypeName}') fingerprint — {shapeCount} shape(s), total={m.Fingerprint?.VertexCount ?? 0}.");
        }

        System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                var femaleCounts = _bodyTypeDetector.SurveyDefaultBodyShapeCounts(Gender.Female);
                var maleCounts = _bodyTypeDetector.SurveyDefaultBodyShapeCounts(Gender.Male);

                BodyTypeProfile? match = null;
                if (femaleCounts != null)
                    match = BodySlideMeasurementEvaluator.FindMatchingProfile(models, femaleCounts, null);
                if (match == null && maleCounts != null)
                    match = BodySlideMeasurementEvaluator.FindMatchingProfile(models, maleCounts, null);

                if (match == null)
                {
                    _logger?.LogMessage("InstalledBodyTypeDetector: no Body Type Profile fingerprint matches the installed default body; leaving selection unchanged.");
                    return;
                }

                string matchedId = match.Id;
                string matchedName = match.Name;
                System.Windows.Application.Current?.Dispatcher?.Invoke(() =>
                {
                    // Don't clobber a profile the user actively picked while the survey ran.
                    if (!ReferenceEquals(SelectedProfile, startupSelection)) return;
                    var vm = Profiles.FirstOrDefault(p => p.Id == matchedId);
                    if (vm == null) return;
                    SelectedProfile = vm;
                    _logger?.LogMessage($"InstalledBodyTypeDetector: auto-selected Body Type Profile '{matchedName}' ({vm.BodyTypeName}) from the installed default body.");
                });
            }
            catch (System.Exception ex)
            {
                _logger?.LogMessage("InstalledBodyTypeDetector: auto-select failed: " + ex.Message);
            }
        });
    }

    /// <summary>Dry-run of <see cref="ApplyAnnotationsToPresets"/>: what applying
    /// <paramref name="profile"/>'s annotations would change right now. Null when the BodySlides menu
    /// isn't available. Resolves presets by (label, gender), first match wins -- the same policy as the
    /// other label-based preset lookups in this editor.</summary>
    internal PresetAnnotationApplier.ApplyPlan? BuildAnnotationApplyPlan(VM_BodyTypeProfile? profile)
    {
        if (profile == null) return null;
        VM_SettingsOBody? oBody;
        try { oBody = _oBodyVM(); } catch { return null; }
        var menu = oBody?.BodySlidesUI;
        if (menu == null) return null;

        var lookup = new Dictionary<(string Label, Gender Gender), BodySlideSetting>();
        foreach (var ph in menu.BodySlidesMale)
        {
            if (ph?.AssociatedModel != null) lookup.TryAdd((ph.AssociatedModel.Label ?? "", Gender.Male), ph.AssociatedModel);
        }
        foreach (var ph in menu.BodySlidesFemale)
        {
            if (ph?.AssociatedModel != null) lookup.TryAdd((ph.AssociatedModel.Label ?? "", Gender.Female), ph.AssociatedModel);
        }

        var knownDescriptors = (oBody!.DescriptorUI?.DumpToViewModels() ?? _patcherState?.OBodySettings?.TemplateDescriptors)?
            .Flatten()
            .Where(d => d?.ID != null)
            .Select(d => (d.ID.Category, d.ID.Value))
            .ToHashSet();

        return PresetAnnotationApplier.Plan(profile.PresetAnnotations,
            (label, gender) => lookup.TryGetValue((label, gender), out var m) ? m : null,
            knownDescriptors);
    }

    /// <summary>
    /// Writes <paramref name="profile"/>'s worklist annotations onto the presets as Manual descriptors.
    /// Worklist verdicts are otherwise only training data for Suggest Measurements / Suggest Rules; this
    /// is the one place they become real preset labels. When any target slot already holds a different
    /// Manual value in the same category, the user is shown the conflicts and may cancel.
    /// </summary>
    private void ApplyAnnotationsToPresets(VM_BodyTypeProfile? profile)
    {
        if (profile == null) return;
        var menu = _oBodyVM()?.BodySlidesUI;
        var plan = BuildAnnotationApplyPlan(profile);
        if (menu == null || plan == null) return;

        if (plan.Changes.Count == 0)
        {
            MessageWindow.DisplayNotificationOK("Apply Annotations to Presets",
                "Nothing to apply: every annotation for " + profile.BodyTypeName + " is already on its preset as a manual descriptor."
                + PresetAnnotationApplier.FormatSkips(plan));
            return;
        }

        if (plan.Conflicts.Count > 0)
        {
            var lines = plan.Conflicts.Take(25).Select(c => "  " + c).ToList();
            if (plan.Conflicts.Count > 25) lines.Add("  ... and " + (plan.Conflicts.Count - 25) + " more");
            bool proceed = MessageWindow.DisplayNotificationYesNo("Replace Existing Manual Descriptors?",
                plan.Conflicts.Count + " preset weight slot(s) already carry a different manual descriptor in the annotated category. "
                + "Applying will replace them with your worklist verdicts:\n\n" + string.Join("\n", lines)
                + "\n\nReplace them? (No cancels the whole apply.)");
            if (!proceed) return;
        }

        // The preset shown in the BodySlides menu keeps its own editable copy of its descriptors and
        // writes it back on save; stash it so this apply isn't overwritten by stale UI state.
        menu.StashAndNullDisplayedBodySlide();
        try
        {
            PresetAnnotationApplier.Execute(plan);
        }
        finally
        {
            menu.RestoreStashedBodySlide();
        }

        _logger?.LogMessage($"BodyTypeProfileEditor: applied {plan.Changes.Count} annotation slot(s) for {profile.BodyTypeName} as manual descriptors ({plan.Conflicts.Count} replaced an existing manual value).");
        MessageWindow.DisplayNotificationOK("Apply Annotations to Presets",
            $"Applied {plan.Changes.Count} annotated weight slot(s) across {plan.Changes.Select(c => c.Preset).Distinct().Count()} preset(s) as manual descriptors."
            + PresetAnnotationApplier.FormatSkips(plan));
        AnnotationQueue?.RefreshPendingApplyCount();
    }

    private void OnAnyKeyVertexPicked(VM_CharacterViewer viewer, BodyShapeViewerExtension.KeyVertexPick pick)
    {
        // Scope picks to the editor's own viewer so the BodySlides-menu viewer doesn't
        // bleed into profile capture when both menus are open.
        if (!ReferenceEquals(viewer, CharacterViewer)) return;

        var profile = SelectedProfile;
        if (profile == null || !profile.CapturePicks) return;
        profile.OnVertexPickedFromViewer(viewer, pick);
    }

    private void OnAnyKeyVertexBoxPicked(VM_CharacterViewer viewer, BodyShapeViewerExtension.KeyVertexBoxPick pick)
    {
        if (!ReferenceEquals(viewer, CharacterViewer)) return;

        var profile = SelectedProfile;
        if (profile == null) return;
        // Box picks bypass the CapturePicks toggle — that toggle gates the per-click
        // single-vertex flow where every Pick Vertex click would otherwise spam the roster.
        // Box confirms are always explicit (a deliberate button press on the pending-box
        // editor, often after the user opened an edit session by clicking a row), so the
        // gate is overly conservative here and would silently swallow the confirm.
        profile.OnBoxPickedFromViewer(viewer, pick);
    }

    private void OnAnyRegionBoxPicked(VM_CharacterViewer viewer, BodyShapeViewerExtension.KeyVertexBoxPick pick)
    {
        if (!ReferenceEquals(viewer, CharacterViewer)) return;

        var profile = SelectedProfile;
        if (profile == null) return;
        // Like box picks, region confirms are an explicit button press ("Confirm as Region" on
        // the pending-box panel), so they bypass the CapturePicks toggle too.
        profile.OnRegionBoxPickedFromViewer(viewer, pick);
    }

    private void OnAnyRegionVertexEdited(VM_CharacterViewer viewer, BodyShapeViewerExtension.RegionVertexEditPick pick)
    {
        if (!ReferenceEquals(viewer, CharacterViewer)) return;

        var profile = SelectedProfile;
        if (profile == null) return;
        // Vertex-edit picks are explicit (the user is in region-vertex-edit mode), so they bypass the
        // CapturePicks toggle like region box confirms.
        profile.OnRegionVertexEditFromViewer(viewer, pick);
    }

    /// <summary>Wires up <see cref="DescriptorFilter"/> using the same factory + dependencies
    /// used by <see cref="VM_BodySlidesMenu.InitializeDescriptorFilter"/>. Two-phase init
    /// because the factory needs <c>VM_SettingsOBody.DescriptorUI</c> and the race-grouping
    /// collection, neither of which is resolvable at editor ctor time (DI order). Call from
    /// <see cref="VM_SettingsOBody"/> after both pieces exist.</summary>
    public void InitializeDescriptorFilter(VM_SettingsOBody oBodyVM, ObservableCollection<VM_RaceGrouping> raceGroupingVMs)
    {
        if (_filterFactory == null || oBodyVM == null) return;
        DescriptorFilter = _filterFactory(oBodyVM.DescriptorUI, raceGroupingVMs, oBodyVM, true, DescriptorMatchMode.All, false);
        DescriptorFilter.IsEditorExpanded = true; // Match Presets filter starts expanded so the descriptor picker is immediately visible

        // Re-run the filter whenever the user's selection changes. The selector fires its
        // Header string off every selection/match-mode change, so subscribing to it is a
        // cheap catch-all for "anything in the filter changed". Skip the initial emission
        // so we don't fire before the scan has any data.
        // Also refresh the Similarity target list and (when the "Show Measurements" toggle
        // is on) the measurement-line overlay off the same signal — both depend entirely
        // on which descriptor(s) the user has selected.
        this.WhenAnyValue(x => x.DescriptorFilter.Header)
            .Skip(1)
            .Subscribe(_ =>
            {
                RefreshSimilarityTargetOptions();
                RefreshMatchPresetMeasurementOverlay();
                RefreshMatchingPresets();
            })
            .DisposeWith(this);

        // Same DI prerequisites (DescriptorUI + race groupings) as the filter, so piggyback
        // on this call site to wire the new annotation editor's descriptor menu too.
        AnnotationEditor.InitializeMenu(oBodyVM, raceGroupingVMs);
        // Must follow InitializeMenu: the queue's category list and its digit legend are read off
        // the annotation editor's descriptor menu, which does not exist until that call.
        AnnotationQueue.InitializeAfterMenu();
    }

    /// <summary>
    /// Rebuilds <see cref="AvailablePresets"/> from the matching gender's BodySlide list
    /// on <see cref="VM_SettingsOBody.BodySlidesUI"/>. Also refreshes
    /// <see cref="FilteredPresets"/> so the picker reflects any current filter text.
    /// Safe to call before the BodySlides menu has been constructed — no-op in that case.
    /// </summary>
    public void RebuildAvailablePresets()
    {
        AvailablePresets.Clear();
        var menu = _oBodyVM?.Invoke()?.BodySlidesUI;
        if (menu == null)
        {
            RebuildFilteredPresets();
            return;
        }

        var source = PreviewGender == Gender.Male ? menu.BodySlidesMale : menu.BodySlidesFemale;
        if (source != null)
        {
            foreach (var ph in source.OrderBy(p => p?.Label ?? "", StringComparer.OrdinalIgnoreCase))
            {
                if (ph == null || ph.IsHiddenAndDisabled) continue;
                AvailablePresets.Add(ph);
            }
        }
        RebuildFilteredPresets();
    }

    private void RebuildFilteredPresets(bool applyPresetWeightToken = false)
    {
        FilteredPresets.Clear();
        string filter = PresetFilterText?.Trim() ?? "";
        // A pasted "{preset}@{weight}" filters on the name part; see the selection step below.
        bool isToken = PresetWeightToken.TryParse(filter, out string tokenName, out int tokenWeight);
        if (isToken) filter = tokenName;
        bool hasFilter = filter.Length > 0;

        // Body-type gate: only show presets that fit the profile's BodyTypeName (SliderGroup or
        // CompatibleBodyTypes, i.e. presets the registry assigns to this body).
        // Skip gating when no profile is selected or BodyTypeName is unset, so the user
        // sees all presets instead of an empty dropdown that would look broken.
        string bodyType = SelectedProfile?.BodyTypeName?.Trim() ?? "";
        bool gateByBodyType = bodyType.Length > 0;

        foreach (var ph in AvailablePresets)
        {
            if (gateByBodyType)
            {
                if (ph?.AssociatedModel == null || !ph.AssociatedModel.FitsBodyType(bodyType)) continue;
            }
            if (!hasFilter || (ph != null && ph.Label != null
                && ph.Label.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0))
            {
                FilteredPresets.Add(ph!);
            }
        }

        // Full-name match on a pasted "{preset}@{weight}": load that slice immediately. The
        // weight is applied only when the Weight combo offers it, so the combo never shows
        // blank against an off-list value; otherwise the current weight is kept.
        if (isToken && applyPresetWeightToken && !IsScanning)
        {
            var exact = FilteredPresets.FirstOrDefault(p => string.Equals(p.Label, tokenName, StringComparison.Ordinal))
                ?? FilteredPresets.FirstOrDefault(p => string.Equals(p.Label, tokenName, StringComparison.OrdinalIgnoreCase));
            if (exact != null)
            {
                if (AvailableWeights.Contains(tokenWeight)) PreviewWeight = tokenWeight;
                SelectedPreset = exact;
            }
        }
    }

    /// <summary>
    /// Loads the configured preview NPC for the current weight and applies the selected
    /// preset's BodySlide deformation. Mirrors <see cref="VM_BodySlideSetting.RefreshPreview"/>'s
    /// NPC-resolution policy so behavior matches the main BodySlides menu.
    /// </summary>
    private async System.Threading.Tasks.Task RefreshPreviewAsync()
    {
        // Claim a generation slot. The PropertyChanged handler kicks off this method
        // every time SelectedPreset, PreviewWeight, PreviewGender, or PreviewNpcOverride
        // changes — and LoadScanResultInViewer flips two or three of those in sequence per
        // click, firing this method 2-3× back-to-back. Snapshot all the read-from-VM inputs
        // now (so an in-flight call doesn't observe a newer setter's value mid-flight) and
        // re-check our generation after the LoadNpcAsync await so older calls bail before
        // their ApplyBodySlide races against the newer call's deformation.
        int myGen = ++_refreshPreviewGeneration;
        var snapshotPreset = PreviewPresetModel;
        int snapshotWeight = PreviewWeight;
        Gender snapshotGender = PreviewGender;
        FormKey snapshotNpcOverride = PreviewNpcOverride;
        var snapshotProfile = SelectedProfile;

        try
        {
            if (snapshotPreset == null || lk == null) return;

            FormKey npc = FormKey.Null;
            if (!snapshotNpcOverride.IsNull)
            {
                npc = snapshotNpcOverride;
            }
            else
            {
                var preview = _patcherState?.OBodySettings?.PreviewNpcs;
                if (preview != null && preview.WeightPreviewNpcs.TryGetValue(snapshotWeight, out var pair) && pair != null)
                {
                    npc = snapshotGender == Gender.Female ? pair.FemaleNpc : pair.MaleNpc;
                }
            }

            if (npc.IsNull)
            {
                _logger?.LogMessage("BodyTypeProfileEditor: no preview NPC configured for weight " + snapshotWeight + " (" + snapshotGender + ")");
                return;
            }

            await CharacterViewer.LoadNpcAsync(npc, lk);

            // A newer RefreshPreviewAsync call has superseded us — its captured (preset,
            // weight) is the canonical "what the user wants to see" now, so bail before
            // ApplyBodySlide. Without this we'd ApplyBodySlide with our stale snapshot
            // after a later call already applied the fresh one (or worse, our call wins
            // and the user sees old-preset-at-new-weight).
            if (myGen != _refreshPreviewGeneration) return;

            CharacterViewer.ApplyBodySlide(snapshotPreset, snapshotWeight);

            // Point the active profile at this viewer so live measurement readouts have
            // a source and pick-capture routes into the right profile by default. Use the
            // snapshot too — SelectedProfile might have changed under us, and the older
            // value's measurements are what our just-applied deformation belongs to.
            if (snapshotProfile != null)
            {
                snapshotProfile.AttachViewer(CharacterViewer);
                snapshotProfile.RefreshMeasurementValues();
            }
        }
        catch (Exception ex)
        {
            _logger?.LogError("BodyTypeProfileEditor.RefreshPreviewAsync failed: " + ExceptionLogger.GetExceptionStack(ex));
        }
    }

    /// <summary>The Sliders tab: preset slider table, editable readout, heatmap, Save / Save As.</summary>
    public VM_AutoAnnotationSliders Sliders { get; }

    /// <summary>Rebuilds the Sliders tab's preset table (slider catalog may have changed). Called when the tab is shown.</summary>
    internal void RefreshSlidersTabIfStale() => Sliders.RebuildPresetRows();

    /// <summary>The preset model the viewer, live measurements and Slider conditions use for the
    /// selected preset: the Sliders tab's working copy while it holds unsaved edits, else the preset.</summary>
    public BodySlideSetting? PreviewPresetModel => (Sliders?.PreviewModelFor(SelectedPreset?.AssociatedModel) ?? SelectedPreset?.AssociatedModel)?.AsBodyType(SelectedProfile?.BodyTypeName);

    /// <summary>Re-applies the preview morph without reloading the NPC -- after a slider edit in the
    /// Sliders tab -- and refreshes the live readouts.</summary>
    internal void ReapplyPreviewMorph()
    {
        var model = PreviewPresetModel;
        if (model == null) return;
        CharacterViewer.ApplyBodySlide(model, PreviewWeight);
        SelectedProfile?.RefreshMeasurementValues();
    }

    /// <summary>Logs a one-line diagnostic to the patcher's main log. Used by sub-VMs (suggest pass, etc.).</summary>
    internal void LogMessage(string message)
    {
        _logger?.LogMessage("BodyTypeProfileEditor: " + message);
    }

    // ---------- Match Presets: scan + filter ----------

    private System.Threading.CancellationTokenSource _scanCts;

    /// <summary>Opens a <see cref="Window_MeasurementHistogram"/> for the named measurement
    /// on <paramref name="profile"/>, driving a scan first if the cache is stale so the
    /// histogram always reflects current geometry. The window is non-modal
    /// (<see cref="System.Windows.Window.Show"/>, not ShowDialog) so the user can keep it
    /// open while continuing to edit measurements / rules in the main editor. The histogram
    /// VM takes a snapshot of the cache at open time — re-clicking H after a re-scan opens
    /// a fresh window with the updated numbers.
    /// <para>Guards against re-entry while a scan is already in progress (returns silently);
    /// the row's command's canExecute keeps the H button enabled by name presence, so
    /// during a scan a click is a no-op rather than a queued action — matches the behavior
    /// of <see cref="ScanAllPresetsCommand"/>'s !IsScanning gate.</para></summary>
    public async System.Threading.Tasks.Task OpenMeasurementHistogramAsync(
        VM_BodyTypeProfile profile, VM_MeasurementDefinition definition)
    {
        if (profile == null || definition == null) return;
        string name = definition.Name?.Trim() ?? "";
        if (string.IsNullOrEmpty(name)) return;

        if (IsScanning) return;

        // Drive a scan when the cache may not reflect current geometry. Same gate the
        // Match Presets tab uses: MeasurementCacheStale flips on any edit that affects
        // the underlying numbers (KeyVertex / MeasurementDefinition edits, profile
        // switch). An empty cache (never scanned) also triggers a scan because the
        // histogram would otherwise be empty for a workflow where the user opened the
        // profile and immediately clicked H without ever hitting "Scan All Presets".
        if (profile.MeasurementCacheStale || profile.MeasurementCache.Count == 0)
        {
            // RunScanAsync uses SelectedProfile to know which profile to scan, so
            // temporarily ensure it points at the right profile. In practice the row VM
            // can only be clicked when its owning profile IS the selected one (the
            // Measurements grid is only visible for SelectedProfile), so this is a
            // belt-and-braces guard rather than the normal path.
            if (!ReferenceEquals(SelectedProfile, profile)) SelectedProfile = profile;
            await RunScanAsync();
            if (profile.MeasurementCache.Count == 0)
            {
                // Scan completed but produced no entries — probably no presets matched the
                // profile's body type. Surface a notification instead of opening an empty
                // window.
                MessageWindow.DisplayNotificationOK(
                    "No data for histogram",
                    $"No cached measurements available for '{name}'. The scan returned no (preset, weight) entries — check that this profile's Body Type matches at least one preset's SliderGroup.");
                return;
            }
        }

        var histogramVm = new VM_MeasurementHistogram(profile, definition);
        if (histogramVm.TotalSamples == 0)
        {
            MessageWindow.DisplayNotificationOK(
                "No data for histogram",
                $"The cache has entries but '{name}' couldn't be evaluated on any of them (every value is null). Re-scan with Verbose Scan enabled to diagnose, or fix any invalid vertex refs on this row.");
            return;
        }

        var window = new Window_MeasurementHistogram
        {
            DataContext = histogramVm,
        };
        window.Show();
    }

    /// <summary>Runs the classifier (including drafts) across every BodySlide preset whose
    /// <c>SliderGroup</c> matches <see cref="VM_BodyTypeProfile.BodyTypeName"/>, at every
    /// weight in <c>DefaultWeightSlots</c>, caching matched descriptors on the profile. Drives
    /// the viewer sequentially (GL is UI-thread-only) so the user sees the mesh flicker
    /// through presets; progress reports via <see cref="ScanStatus"/> and
    /// <see cref="ScanProgressPercent"/>. Cancellable via <see cref="_scanCts"/>.
    /// <para><paramref name="onlySlices"/> scopes the scan to those (preset, gender, weight) slices --
    /// the annotation queue's "Scan worklist presets only" -- so trying a new measurement on a worklist
    /// doesn't cost a full rescan. Everything else (slider-hash drops, granular fingerprint drops,
    /// derivation, persistence) runs as usual; only the work set is filtered. A scoped scan never
    /// declares the whole cache current: it re-derives <see cref="VM_BodyTypeProfile.MeasurementCacheStale"/>
    /// from the cache's contents, so slices outside the scope that still lack values keep the cache
    /// reported stale.</para></summary>
    public async System.Threading.Tasks.Task RunScanAsync(IReadOnlySet<(string PresetLabel, Gender Gender, int Weight)>? onlySlices = null)
    {
        var profile = SelectedProfile;
        if (profile == null || IsScanning) return;
        var menu = _oBodyVM?.Invoke()?.BodySlidesUI;
        if (menu == null) return;
        var viewer = CharacterViewer;
        if (viewer == null)
        {
            ScanStatus = "No viewer available.";
            return;
        }

        // Cancel any pending debounced auto-rebuild — the scan that's about to start does
        // a strict superset of the rebuild's work, so letting the timer fire afterward
        // would be redundant. (The tick handler's IsScanning guard would also catch it,
        // but cancelling here is cleaner — avoids the deferred no-op work entirely.)
        _scanResultsAutoRebuildTimer?.Stop();
        _pendingAutoRebuildProfile = null;

        var weightSlots = _patcherState?.OBodySettings?.DefaultWeightSlots?.ToList();
        if (weightSlots == null || weightSlots.Count == 0) weightSlots = new List<int> { 0, 100 };

        // Reset progress/status before flipping IsScanning so the UI reflects the fresh
        // scan immediately (Fody fires PropertyChanged on assignment; the yield below
        // lets WPF actually paint the reset before the first ApplyBodySlide blocks the
        // UI thread). Must yield below DispatcherPriority.Render — Task.Yield posts at
        // Normal which preempts Render, leaving the bindings unpainted.
        ScanProgressPercent = 0;
        ScanStatus = "Initializing scan...";
        IsScanning = true;
        _scanCts = new System.Threading.CancellationTokenSource();
        var ct = _scanCts.Token;
        var savedPreset = SelectedPreset;
        var savedWeight = PreviewWeight;
        await Dispatcher.Yield(DispatcherPriority.Background);

        try
        {
            // Same body-type fit (BodySlideSetting.FitsBodyType) as the Key Vertices preset dropdown
            // (VM_BodyTypeProfileEditor.RebuildFilteredPresets). SliderGroup is populated
            // at load time by SaveLoader → ImportBodySlides so both paths see the same
            // non-empty values.
            var bodyType = profile.BodyTypeName?.Trim() ?? "";
            var targets = new List<(VM_BodySlidePlaceHolder ph, Gender gender)>();
            foreach (var ph in menu.BodySlidesMale)
            {
                if (IsScanTarget(ph, bodyType)) targets.Add((ph, Gender.Male));
            }
            foreach (var ph in menu.BodySlidesFemale)
            {
                if (IsScanTarget(ph, bodyType)) targets.Add((ph, Gender.Female));
            }

            // Scoped scan: keep only the presets the scope names; the weight filter is applied where the
            // work set is built (InScope).
            if (onlySlices != null)
            {
                var scopedPresets = new HashSet<(string, Gender)>(onlySlices.Select(s => (s.PresetLabel, s.Gender)));
                targets.RemoveAll(t => !scopedPresets.Contains((t.ph.AssociatedModel.Label ?? "", t.gender)));
            }
            bool InScope(string label, Gender g, int w) => onlySlices == null || onlySlices.Contains((label, g, w));

            int total = onlySlices == null
                ? targets.Count * weightSlots.Count
                : targets.Sum(t => weightSlots.Count(w => InScope(t.ph.AssociatedModel.Label ?? "", t.gender, w)));
            if (VerboseScan)
            {
                _logger?.LogMessage($"BodyTypeProfile scan: body type '{bodyType}' matched {targets.Count} preset(s) × {weightSlots.Count} weight(s) = {total} evaluations.");

                // Surface viewer state vs profile expectations so the user can see at a glance
                // whether the loaded mesh's shape names match the profile's key-vertex
                // ShapeNames and the captured fingerprint. A topology mismatch + 100% failed
                // measurements is almost always a shape-name disagreement here.
                var viewerShapes = viewer.GetCurrentShapeVertexCounts();
                var viewerShapeStr = viewerShapes.Count == 0 ? "(no mesh loaded)" : string.Join(", ", viewerShapes.Select(kv => $"{kv.Key}={kv.Value}"));
                var kvShapes = profile.KeyVertices.Select(k => k.ShapeName).Distinct().OrderBy(s => s).ToList();
                var fingerprintShapes = _patcherState?.OBodySettings?.BodyTypeProfiles
                    ?.FirstOrDefault(p => p.Id == profile.Id)?.Fingerprint?.ShapeVertexCounts?.Keys
                    .OrderBy(s => s).ToList() ?? new List<string>();
                _logger?.LogMessage($"BodyTypeProfile scan diag: viewer shapes = [{viewerShapeStr}]");
                _logger?.LogMessage($"BodyTypeProfile scan diag: key-vertex ShapeNames = [{string.Join(", ", kvShapes)}]; profile fingerprint shapes = [{string.Join(", ", fingerprintShapes)}]");
            }

            if (total == 0)
            {
                profile.ScanResults.Clear();
                profile.SeedDescriptors.Clear();
                RebuildWeightFilterOptions();
                RefreshMatchingPresets();
                ScanStatus = $"No presets tagged with SliderGroup=\"{bodyType}\". Check the BodySlides menu or the profile's Body Type field.";
                return;
            }

            // Note: the pre-(C) wholesale MeasurementCache.Clear() on MeasurementCacheStale
            // has been replaced by the per-measurement granular-drop pass further down (after
            // currentMeasurementFps is computed). MeasurementCacheStale is preserved as an
            // informational flag — it still flips on KV / Measurement edits — but it no
            // longer triggers a full cache wipe. The granular drop achieves the same
            // correctness (stale measurements get rescanned) without throwing away unrelated
            // cached values, and pairs with the partial-fill scan path so only the
            // invalidated names get recomputed.

            // Disk-cache body-mesh hash validation: if the in-memory cache was hydrated from
            // disk under a different body mesh than what the viewer currently has loaded
            // (e.g., user briefly swapped body mods between sessions), the entries are
            // wrong for THIS session — drop them. The on-disk snapshot is keyed by
            // ShapeName so reverting the body mod restores the cache next session.
            //
            // Two-stage validation:
            //   1. Here, guarded on "viewer already has shapes." Most opportunistic case
            //      is the user has been previewing a preset and then clicks Scan; the
            //      viewer is loaded already, we can validate immediately. If viewer is
            //      empty (cold first-scan), skip — defer until the preview-NPC auto-load
            //      below runs. (ComputeBodyMeshHash on an empty shape-counts dict returns
            //      SHA256("") = e3b0c442..., which would false-positive every cold scan.)
            //   2. After preview-NPC auto-load further down, if stage 1 was skipped.
            // Dumped up front: the stage-1 body-mesh check below needs the profile to know
            // which shapes it actually measures.
            var profileModel = profile.DumpToModel();

            bool bodyMeshValidated = false;
            var viewerShapesAtStart = viewer.GetCurrentShapeVertexCounts();
            if (viewerShapesAtStart != null && viewerShapesAtStart.Count > 0)
            {
                bodyMeshValidated = true;
                if (!string.IsNullOrEmpty(profile.LoadedBodyMeshHash))
                {
                    // Hash only the shapes this profile measures. The viewer renders the whole
                    // preview NPC, so hashing every loaded shape made the cache valid only while
                    // the same NPC was previewed. An empty hash means none of the measured shapes
                    // are loaded -- cannot validate, so leave the cache alone.
                    var currentBodyMeshHash = MeasurementCacheStore.ComputeBodyMeshHash(viewerShapesAtStart, profileModel);
                    if (!string.IsNullOrEmpty(currentBodyMeshHash)
                        && !string.Equals(currentBodyMeshHash, profile.LoadedBodyMeshHash, StringComparison.Ordinal))
                    {
                        _logger?.LogMessage(
                            "MeasurementCache: in-memory cache was scanned under body mesh "
                            + profile.LoadedBodyMeshHash.Substring(0, Math.Min(8, profile.LoadedBodyMeshHash.Length))
                            + " but viewer currently has " + currentBodyMeshHash.Substring(0, Math.Min(8, currentBodyMeshHash.Length))
                            + " — clearing in-memory cache for this session. The on-disk snapshot is preserved.");
                        profile.MeasurementCache.Clear();
                        profile.LoadedBodyMeshHash = "";
                    }
                }
            }

            // Per-entry PresetSliderHash validation: drop cached entries whose preset's
            // sliders have changed since the entry was scanned (preset author update,
            // user edit of a custom preset, etc.). The next missing-set computation then
            // picks them up for rescan.
            int droppedStaleSliders = 0;
            foreach (var (ph, gender) in targets)
            {
                var label = ph.AssociatedModel?.Label ?? "";
                var currentSliderHash = MeasurementCacheStore.ComputePresetSliderHash(ph.AssociatedModel);
                foreach (int weight in weightSlots)
                {
                    if (profile.MeasurementCache.TryGetValue((label, gender, weight), out var memEntry)
                        && !string.IsNullOrEmpty(memEntry.PresetSliderHash)
                        && !string.Equals(memEntry.PresetSliderHash, currentSliderHash, StringComparison.Ordinal))
                    {
                        profile.MeasurementCache.Remove((label, gender, weight));
                        droppedStaleSliders++;
                    }
                }
            }
            if (droppedStaleSliders > 0)
            {
                _logger?.LogMessage(
                    $"MeasurementCache: dropped {droppedStaleSliders} cached entries whose preset "
                    + "sliders have changed since the last scan (preset updates).");
            }

            // Compute the work set: keys this scan needs that aren't in the cache yet OR
            // are cached but missing values for one or more currently-defined measurements
            // (i.e., a new MeasurementDefinition was added since the cache entry was last
            // scanned — its name isn't in entry.Measurements). Without the completeness
            // check, a hydrated cache entry would look "done" via ContainsKey alone, the
            // all-hit fast path would fire, and the new measurement would silently never
            // get computed (rules referencing it then fail to match with no diagnostic).
            // <para>A prior scan from the other tab (Label-Then-Suggest) at overlapping
            // weights populates cache entries that this scan can reuse — that's the whole
            // point of the shared cache.</para>
            // Disabled measurements (MeasurementDefinition.Enabled = false) are not "current": they are never
            // cached, and the granular pass below drops any values they still hold. A disabled operand of an
            // enabled ratio is still computed when the ratio needs filling (derived from cached terms below, or
            // evaluated on the mesh via the evaluator's WithRatioOperands widening), but only the ratio is stored.
            var activeMeasNames = MeasurementMath.CachedMeasurementNames(profileModel.Measurements);
            var currentMeasNames = new HashSet<string>(StringComparer.Ordinal);
            if (profileModel.Measurements != null)
            {
                foreach (var def in profileModel.Measurements)
                {
                    if (def == null || string.IsNullOrEmpty(def.Name)) continue;
                    if (!activeMeasNames.Contains(def.Name)) continue;
                    currentMeasNames.Add(def.Name);
                }
            }
            // Per-measurement fingerprints for the in-session granular invalidation pass.
            // Computed once here; reused both to validate existing entries (dropping stale
            // measurements) and to tag freshly-scanned / partially-filled values.
            var currentMeasurementFps = MeasurementCacheStore.ComputeAllMeasurementFingerprints(
                profileModel.Measurements, profileModel.KeyVertices, profileModel.Regions);

            // Granular per-measurement invalidation. Replaces the pre-(C) wholesale
            // MeasurementCache.Clear() that fired whenever a KeyVertex or MeasurementDefinition
            // edit set MeasurementCacheStale=true. For every cached entry, drop just the
            // measurements whose stored fingerprint no longer matches the current one (because
            // the definition or one of its dependent KVs was edited this session); other
            // measurements stay cached. Names with no stored fingerprint (pre-(C) entries,
            // entries from third-party writers that don't track Fps) are dropped conservatively
            // so the next scan reproduces them under a known fingerprint. The partial-fill
            // pass below picks up the dropped names and recomputes only those.
            int droppedStaleMeasurements = 0;
            int affectedEntries = 0;
            foreach (var memEntry in profile.MeasurementCache.Values)
            {
                if (memEntry == null) continue;
                bool entryAffected = false;
                // Snapshot the keys before iterating so we can mutate Measurements/Fps during the walk.
                foreach (var name in memEntry.Measurements.Keys.ToList())
                {
                    bool drop = false;
                    if (!memEntry.MeasurementFingerprints.TryGetValue(name, out var storedFp))
                    {
                        drop = true; // No tracked Fp — conservative drop.
                    }
                    else if (!currentMeasurementFps.TryGetValue(name, out var currentFp))
                    {
                        drop = true; // Measurement no longer defined — value is unreachable.
                    }
                    else if (!string.Equals(storedFp, currentFp, StringComparison.Ordinal))
                    {
                        drop = true; // Fingerprint drift — definition or dependent KV edited.
                    }
                    if (drop)
                    {
                        memEntry.Measurements.Remove(name);
                        memEntry.MeasurementFingerprints.Remove(name);
                        droppedStaleMeasurements++;
                        entryAffected = true;
                    }
                }
                if (entryAffected) affectedEntries++;
            }
            if (droppedStaleMeasurements > 0)
            {
                _logger?.LogMessage(
                    $"MeasurementCache: granular invalidation dropped {droppedStaleMeasurements} stale "
                    + $"measurement value(s) across {affectedEntries} cached entries; the partial-fill "
                    + "pass below will recompute them.");
            }

            // Derivation pass: fill, without any mesh work, every missing measurement that can be
            // assembled from values the entry already holds (e.g. a new ratio of two cached distances,
            // or a distance recovered from a cached ratio and its cached other operand). Everything
            // left in each entry has a current fingerprint at this point, which is what makes the
            // derivation sound (see MeasurementDerivation). Filled names drop out of the missing-set
            // computation below, so when every missing value derives, the all-hit fast path runs and
            // no preset body is built at all. Runs over every cached entry, including presets this
            // scan skips (hidden-and-disabled), since it costs nothing and keeps them complete.
            int derivedValues = 0, derivedEntries = 0;
            if (profileModel.Measurements != null && currentMeasNames.Count > 0)
            {
                foreach (var memEntry in profile.MeasurementCache.Values)
                {
                    if (memEntry == null) continue;
                    List<string>? need = null;
                    foreach (var name in currentMeasNames)
                    {
                        if (!memEntry.Measurements.ContainsKey(name)) (need ??= new List<string>()).Add(name);
                    }
                    if (need == null) continue;

                    var derived = MeasurementDerivation.Derive(profileModel.Measurements, memEntry.Measurements, need);
                    if (derived.Count == 0) continue;
                    foreach (var d in derived)
                    {
                        if (!currentMeasurementFps.TryGetValue(d.Key, out var fp)) continue;
                        memEntry.Measurements[d.Key] = d.Value;
                        memEntry.MeasurementFingerprints[d.Key] = fp;
                        derivedValues++;
                    }
                    derivedEntries++;
                }
            }
            if (derivedValues > 0)
            {
                _logger?.LogMessage(
                    $"MeasurementCache: derived {derivedValues} missing measurement value(s) across {derivedEntries} "
                    + "cached entries from values already cached (no mesh work needed for those).");
            }

            // Each work-item is either a "full" scan (NamesAllowlist == null → evaluate
            // every measurement, replace the cache entry) or a "partial" fill
            // (NamesAllowlist != null → evaluate only those names, merge into the existing
            // entry). The partial path mesh-deforms once per entry like a full scan but
            // skips the per-vertex computation for measurements already cached, and skips
            // rule evaluation entirely (descriptors are re-derived post-scan). On an
            // add-one-measurement workflow this turns 25k × N measurement evals into
            // 25k × 1, plus zero rule passes.
            var missing = new List<(VM_BodySlidePlaceHolder ph, Gender gender, int weight, HashSet<string>? namesAllowlist)>();
            int partialEntries = 0;
            int partialMeasurementsTotal = 0;
            foreach (var (ph, gender) in targets)
            {
                var label = ph.AssociatedModel.Label ?? "";
                foreach (int weight in weightSlots)
                {
                    if (!InScope(label, gender, weight)) continue;
                    if (!profile.MeasurementCache.TryGetValue((label, gender, weight), out var entry))
                    {
                        missing.Add((ph, gender, weight, null));
                        continue;
                    }
                    // Cached but possibly incomplete. Collect every current measurement
                    // name absent from entry.Measurements — these are the names the
                    // partial-fill pass needs to compute. A null VALUE inside Measurements
                    // is fine (that's the "evaluator couldn't compute this here" sentinel);
                    // what we're checking is presence of the KEY.
                    HashSet<string>? missingNames = null;
                    foreach (var name in currentMeasNames)
                    {
                        if (!entry.Measurements.ContainsKey(name))
                        {
                            missingNames ??= new HashSet<string>(StringComparer.Ordinal);
                            missingNames.Add(name);
                        }
                    }
                    if (missingNames != null)
                    {
                        missing.Add((ph, gender, weight, missingNames));
                        partialEntries++;
                        partialMeasurementsTotal += missingNames.Count;
                    }
                }
            }
            if (partialEntries > 0)
            {
                _logger?.LogMessage(
                    $"MeasurementCache: {partialEntries} cached entries lack values for one or "
                    + "more currently-defined measurements (likely a measurement definition was "
                    + $"added since the last scan); partial-filling {partialMeasurementsTotal} "
                    + "measurement value(s) without re-evaluating measurements already cached.");
            }
            int reused = total - missing.Count;

            // All-hit fast path: every (preset, weight) slot is already cached. No mesh
            // work, no preview-NPC load, no viewer dependency. Just re-derive descriptors
            // from cached measurements + current rules.
            if (missing.Count == 0)
            {
                profile.RebuildScanResultsFromCache(profileModel, includeDrafts: true);
                int withMatchesAll = profile.ScanResults.Count(kv => kv.Value.Count > 0);
                int emptyAll = profile.ScanResults.Count - withMatchesAll;
                ScanStatus = $"Rebuilt from cache: {total} slice(s) reused, no scan needed. {withMatchesAll} with matches, {emptyAll} empty.";
                profile.ScanResultsStale = false;
                MarkScanCurrent(profile, onlySlices != null);
                ScanProgressPercent = 100;
                RebuildWeightFilterOptions();
                RefreshMatchingPresets();
                profile.RefreshSelectedNodeMatchingPresets();
                // Persist on the all-hit path too so updated fingerprints (e.g. a
                // measurement definition was edited but ended up producing the same fp set)
                // and refreshed LastUsed timestamps round-trip to disk.
                PersistMeasurementCacheToDisk(profile);
                RefreshCacheStatusSummary();
                return;
            }

            // Pre-flight: the scan deforms whatever body mesh is currently in the viewer
            // through every preset. If the viewer is empty (first-open with no preset
            // selected; GL context loss with no SelectedPreset to auto-recover from;
            // viewer reset / dispose), every ApplyBodySlide call below would hit the
            // _cachedBodyMeshes.Count == 0 early-return path in CharacterViewer and
            // produce N queue-and-discard cycles with zero deformations and zero matches.
            // Auto-load a configured preview NPC so the scan is self-sufficient.
            if (viewer.GetCurrentShapeVertexCounts().Count == 0)
            {
                if (lk == null)
                {
                    ScanStatus = "No load order link cache available — cannot auto-load a preview NPC.";
                    return;
                }

                Gender loadGender = missing[0].gender;
                var previewSettings = _patcherState?.OBodySettings?.PreviewNpcs;
                FormKey loadNpc = FormKey.Null;
                if (previewSettings != null)
                {
                    if (previewSettings.WeightPreviewNpcs.TryGetValue(PreviewWeight, out var pair) && pair != null)
                    {
                        loadNpc = loadGender == Gender.Female ? pair.FemaleNpc : pair.MaleNpc;
                    }
                    // Fallback to any other configured weight slot for the same gender so the
                    // scan still proceeds when PreviewWeight's slot is empty.
                    if (loadNpc.IsNull)
                    {
                        foreach (var kv in previewSettings.WeightPreviewNpcs)
                        {
                            if (kv.Value == null) continue;
                            var candidate = loadGender == Gender.Female ? kv.Value.FemaleNpc : kv.Value.MaleNpc;
                            if (!candidate.IsNull) { loadNpc = candidate; break; }
                        }
                    }
                }

                if (loadNpc.IsNull)
                {
                    ScanStatus = $"No preview NPC configured for {loadGender}. Set one in OBody settings → Preview NPCs.";
                    return;
                }

                ScanStatus = $"Loading preview NPC for {loadGender}...";
                await viewer.LoadNpcAsync(loadNpc, lk);

                // LoadNpcAsync returns once the scene is queued; the GL upload that populates
                // _cachedBodyMeshes happens on the next render frame in ProcessPendingScene.
                // Poll until shapes appear so the first iteration's ApplyBodySlide hits the
                // direct-deform path. 60 × 50ms = 3s ceiling: plenty for a normal load,
                // short enough to fail loudly if something is wrong.
                int waitTicks = 0;
                while (viewer.GetCurrentShapeVertexCounts().Count == 0 && waitTicks++ < 60 && !ct.IsCancellationRequested)
                {
                    await System.Threading.Tasks.Task.Delay(50);
                }

                if (viewer.GetCurrentShapeVertexCounts().Count == 0)
                {
                    ScanStatus = "Preview NPC load did not commit a renderable scene — cannot scan.";
                    return;
                }
            }

            // Stage-2 body-mesh validation: fires only if the initial validation was
            // skipped (viewer was empty at scan entry). The preview-NPC auto-load above has
            // now committed a renderable scene, so the viewer is loaded — we can compute a
            // real hash and compare to the cache snapshot's saved hash. A mismatch means
            // the in-memory cache values are wrong for THIS session; clear them and rebuild
            // the missing-set to scan every entry from scratch.
            if (!bodyMeshValidated)
            {
                var viewerShapesAfterLoad = viewer.GetCurrentShapeVertexCounts();
                if (viewerShapesAfterLoad != null && viewerShapesAfterLoad.Count > 0
                    && !string.IsNullOrEmpty(profile.LoadedBodyMeshHash))
                {
                    var currentBodyMeshHash = MeasurementCacheStore.ComputeBodyMeshHash(viewerShapesAfterLoad, profileModel);
                    if (!string.IsNullOrEmpty(currentBodyMeshHash)
                        && !string.Equals(currentBodyMeshHash, profile.LoadedBodyMeshHash, StringComparison.Ordinal))
                    {
                        _logger?.LogMessage(
                            "MeasurementCache: in-memory cache was scanned under body mesh "
                            + profile.LoadedBodyMeshHash.Substring(0, Math.Min(8, profile.LoadedBodyMeshHash.Length))
                            + " but viewer currently has " + currentBodyMeshHash.Substring(0, Math.Min(8, currentBodyMeshHash.Length))
                            + " (detected after preview-NPC load) — clearing in-memory cache for this session. "
                            + "The on-disk snapshot is preserved.");
                        profile.MeasurementCache.Clear();
                        profile.LoadedBodyMeshHash = "";
                        // Rebuild the missing set against the empty cache: every (preset,
                        // gender, weight) is now a full-scan target. Reset reused +
                        // partial-fill counters so the status line is honest.
                        missing.Clear();
                        foreach (var (ph, gender) in targets)
                        {
                            foreach (int weight in weightSlots)
                            {
                                if (InScope(ph.AssociatedModel.Label ?? "", gender, weight))
                                    missing.Add((ph, gender, weight, null));
                            }
                        }
                        reused = 0;
                        partialEntries = 0;
                        partialMeasurementsTotal = 0;
                    }
                }
            }

            // The viewer now holds the body every row below would be measured on.
            var baseMeshDecision = ValidateBaseMeshForScan(profile, viewer, profileModel);
            if (baseMeshDecision == BaseMeshScanDecision.Cancelled)
            {
                ScanStatus = "Scan cancelled: the loaded body does not match this profile's reference body.";
                return;
            }
            if (baseMeshDecision == BaseMeshScanDecision.ProceedCacheCleared)
            {
                missing.Clear();
                foreach (var (ph, gender) in targets)
                {
                    foreach (int weight in weightSlots)
                    {
                        if (InScope(ph.AssociatedModel.Label ?? "", gender, weight))
                            missing.Add((ph, gender, weight, null));
                    }
                }
                reused = 0;
                partialEntries = 0;
                partialMeasurementsTotal = 0;
            }

            // Region-volume prep. MeasurementKind.RegionVolume integrates a body region's volume
            // against a per-weight sliders-0 reference mesh: the region's box selects a surface
            // patch on the zeroed body, which RegionVolumeEvaluator bakes once (per weight) into a
            // topology-stable ResolvedRegion. Per preset we only re-evaluate that baked region
            // against the deformed positions, so the expensive clip / boundary-loop / validate work
            // runs once per body per weight here, not once per (preset, weight). Resolving per
            // weight (rather than once) keeps the patch selection consistent with the weight being
            // measured — the zeroed body at weight 100 differs from weight 0. Skipped entirely when
            // the profile defines no RegionVolume measurements (the common case), so no zero-morph
            // reference pass runs.
            //
            // The reference comes from GetZeroedShapePositions, which computes the sliders-0 mesh at
            // a weight without touching the viewer's live geometry — the same source the editor's
            // interactive region resolves use. This pass used to push an empty MorphSet through
            // ApplyMorphSet and read CpuPositions back, which raced the viewer's two readiness
            // queues: when a scene rebuild was still in flight at scan start, the priming
            // ApplyBodySlide parked in SynthEbdViewerHostState's queue while a slot's ApplyMorphSet
            // parked in the VM's, and on commit the VM drained its zeroed morph first and the host
            // then replayed the priming preset over it. That slot's region was baked on a deformed
            // mesh, so its curated vertex edits all missed and the box fell back to a plain clip:
            // BellyVolume read ~21% high at weight 25 only, across the whole cache (OBody tracker D36).
            Dictionary<int, Dictionary<string, RegionVolumeEvaluator.ResolvedRegion>> resolvedRegionsByWeight = null;
            bool hasRegionVolumes = profileModel.Measurements != null
                && profileModel.Measurements.Any(m => m != null && MeasurementMath.ReadsRegion(m.Kind));
            // Region-strategy key vertices also need their region resolved, even with no RegionVolume
            // measurement, so the scan can pick their member-set anchor.
            bool hasRegionKeyVertices = profileModel.KeyVertices != null
                && profileModel.KeyVertices.Any(k => k != null && k.Strategy == KeyVertexStrategy.Region);
            if ((hasRegionVolumes || hasRegionKeyVertices) && profileModel.Regions != null && profileModel.Regions.Count > 0)
            {
                resolvedRegionsByWeight = new Dictionary<int, Dictionary<string, RegionVolumeEvaluator.ResolvedRegion>>();
                foreach (int wSlot in missing.Select(x => x.weight).Distinct())
                {
                    if (ct.IsCancellationRequested) break;
                    if (viewer.GetCurrentShapeVertexCounts().Count == 0) continue; // viewer unloaded mid-prep
                    var resolved = RegionVolumeEvaluator.ResolveRegions(
                        profileModel.Regions,
                        shape => viewer.BodyShape().GetZeroedShapePositions(shape, wSlot),
                        shape => viewer.GetShapeIndices(shape),
                        logMisses: msg => _logger?.LogMessage($"{msg} (scan reference @ weight {wSlot})"));
                    resolvedRegionsByWeight[wSlot] = resolved;
                    if (VerboseScan)
                    {
                        foreach (var rkv in resolved)
                        {
                            var rr = rkv.Value;
                            _logger?.LogMessage(rr.IsValid
                                ? $"RegionVolume: resolved '{rkv.Key}' @ weight {wSlot} — {rr.LoopCount} cap loop(s), zeroed volume {rr.ZeroedVolume:F1}"
                                : $"RegionVolume: region '{rkv.Key}' @ weight {wSlot} REJECTED — {rr.Diagnostic}");
                        }
                    }
                }
            }

            int done = 0;
            int staleSkipped = 0; // live path: rows whose preset never reached the viewer (see WaitForBodySlideAppliedAsync)
            ScanProgressPercent = 0;

            // Seed context for the per-iteration Evaluate calls below: assembled once (VM dumps),
            // no preset lookup needed since each iteration holds its preset model directly.
            var scanSeedContext = BuildExternalDescriptorSeedContext(includePresetLookup: false);

            // Diagnostics for "scan returns zero matches" investigations. Captured even when
            // VerboseScan is off (cheap dictionary copies); only emitted on completion when
            // the toggle is on. Identical first/last snapshots across many presets imply the
            // mesh isn't being re-deformed (ApplyBodySlide queueing or stale CpuPositions).
            // Only iterated entries (cache misses) participate; cached hits don't re-deform.
            Dictionary<string, float> firstMeasSnapshot = null;
            Dictionary<string, float> lastMeasSnapshot = null;
            string firstLabel = null;
            string lastLabel = null;

            // Persist measurements (not descriptors) into the shared cache. Descriptors
            // are derived later via DeriveDescriptorsFor + the profile's current rules.
            // Shared by the live and headless paths. Two cases:
            // - Full scan: build a fresh MeasurementCacheEntry with every defined
            //   measurement (null for failures, preserving the "could not compute"
            //   signal), tagged with the current PresetSliderHash. Replaces any prior
            //   entry under the same key.
            // - Partial fill: locate the existing entry, write only the names in
            //   namesAllowlist into it, leaving sibling measurements and the entry's
            //   PresetSliderHash / TopologyMismatch flags untouched (the entry survived
            //   the slider-hash and body-mesh validation passes that decided it was
            //   reusable — those metadata fields are still correct).
            void StoreScanResult(BodySlideSetting model, Gender gender, int weight, HashSet<string>? namesAllowlist,
                BodySlideMeasurementEvaluator.EvaluationResult result)
            {
                var cacheKey = (model.Label ?? "", gender, weight);
                if (namesAllowlist != null)
                {
                    if (!profile.MeasurementCache.TryGetValue(cacheKey, out var existingEntry))
                    {
                        // The entry vanished between detection and execution (shouldn't
                        // happen on the UI thread, but be defensive). Fall back to a full
                        // write so we don't silently drop the values we just computed.
                        existingEntry = new VM_BodyTypeProfile.MeasurementCacheEntry
                        {
                            TopologyMismatch = result.TopologyMismatch,
                            PresetSliderHash = MeasurementCacheStore.ComputePresetSliderHash(model),
                        };
                        profile.MeasurementCache[cacheKey] = existingEntry;
                    }
                    foreach (var name in namesAllowlist)
                    {
                        existingEntry.Measurements[name] = result.Measurements.TryGetValue(name, out var v)
                            ? (float?)v
                            : null;
                        // Tag each freshly-computed value with the fingerprint that produced
                        // it (granular-drop pass uses this on the next scan to detect drift).
                        if (currentMeasurementFps.TryGetValue(name, out var fp))
                            existingEntry.MeasurementFingerprints[name] = fp;
                    }
                }
                else
                {
                    var entry = new VM_BodyTypeProfile.MeasurementCacheEntry
                    {
                        TopologyMismatch = result.TopologyMismatch,
                        PresetSliderHash = MeasurementCacheStore.ComputePresetSliderHash(model),
                    };
                    if (profileModel.Measurements != null)
                    {
                        foreach (var def in profileModel.Measurements)
                        {
                            if (def == null || string.IsNullOrEmpty(def.Name)) continue;
                            if (!currentMeasNames.Contains(def.Name)) continue; // disabled: never cached
                            entry.Measurements[def.Name] = result.Measurements.TryGetValue(def.Name, out var v)
                                ? (float?)v
                                : null;
                            if (currentMeasurementFps.TryGetValue(def.Name, out var fp))
                                entry.MeasurementFingerprints[def.Name] = fp;
                        }
                    }
                    profile.MeasurementCache[cacheKey] = entry;
                }
            }

            // Headless path (default): measure every row off the UI thread without driving the viewer
            // (HeadlessMeasurementScan). The live path below is kept for watching the scan: it applies each
            // preset to the viewer, so the body visibly changes as rows are measured. If the viewer can't
            // supply a headless deformer, fall back to the live path.
            //
            // A scene rebuild in flight (e.g. the preview NPC the editor started loading when the menu
            // opened) makes the viewer refuse a headless deformer until it commits, even though the
            // previous scene's shapes still count as "loaded". That is transient, so wait for it rather
            // than falling back: the fallback is for conditions that won't clear on their own. Skipped
            // in the software fallback, where the GL scene never commits.
            if (!WatchScanLive && !viewer.CanDeformShapes && !viewer.RenderingUnavailable)
            {
                ScanStatus = "Waiting for the viewer to finish loading...";
                int readyTicks = 0;
                while (!viewer.CanDeformShapes && readyTicks++ < 200 && !ct.IsCancellationRequested)
                {
                    await System.Threading.Tasks.Task.Delay(50);
                }
                if (ct.IsCancellationRequested)
                {
                    ScanStatus = "Scan cancelled before it started.";
                    return;
                }
            }
            HeadlessMeasurementScan? headlessScan = WatchScanLive
                ? null
                : HeadlessMeasurementScan.TryCreate(viewer, profileModel, missing.Select(m => m.ph.AssociatedModel.AsBodyType(profileModel.BodyTypeName)));
            if (!WatchScanLive && headlessScan == null)
            {
                _logger?.LogMessage("BodyTypeProfile scan: headless measurement unavailable for the current scene "
                    + "(no deformable shape the profile references, scene mid-rebuild, or BodySlide disabled); "
                    + "scanning through the viewer instead.");
            }
            if (headlessScan != null)
            {
                var rows = missing.Select(m => new HeadlessMeasurementScan.Row(m.ph.AssociatedModel.AsBodyType(profileModel.BodyTypeName), m.gender, m.weight, m.namesAllowlist)).ToList();
                string cachedNote = reused > 0 ? $" ({reused} cached)" : "";
                ScanStatus = $"Measuring {rows.Count} slice(s) headless{cachedNote}...";
                var progress = new Progress<int>(n =>
                {
                    ScanProgressPercent = rows.Count == 0 ? 100 : (n * 100) / rows.Count;
                    ScanStatus = $"Measuring {n}/{rows.Count} (headless){cachedNote}";
                });
                Exception? headlessError = null;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var results = await System.Threading.Tasks.Task.Run(
                    () => headlessScan.Run(rows, resolvedRegionsByWeight, ct, progress, out headlessError));
                sw.Stop();
                int failedRows = 0;
                for (int i = 0; i < rows.Count; i++)
                {
                    if (results[i] is not { } r)
                    {
                        if (!ct.IsCancellationRequested) failedRows++;
                        continue;
                    }
                    StoreScanResult(rows[i].Preset, rows[i].Gender, rows[i].Weight, rows[i].NamesAllowlist, r);
                    done++;
                }
                ScanProgressPercent = (done * 100) / Math.Max(1, missing.Count);
                _logger?.LogMessage($"BodyTypeProfile scan: measured {done} slice(s) headless in {sw.Elapsed.TotalSeconds:F1}s"
                    + (failedRows > 0 ? $"; {failedRows} slice(s) failed and stay uncached" : "") + ".");
                if (headlessError != null)
                {
                    _logger?.LogError("BodyTypeProfile scan: headless measurement error (first of "
                        + failedRows + "): " + ExceptionLogger.GetExceptionStack(headlessError));
                }
            }

            foreach (var (ph, gender, weight, namesAllowlist) in headlessScan == null ? missing : new())
            {
                if (ct.IsCancellationRequested) break;
                var model = ph.AssociatedModel.AsBodyType(profileModel.BodyTypeName);

                // Mid-scan viewer-empty guard. The pre-flight at scan start ensured the
                // viewer had a mesh, but the user can navigate off the editor tab during a
                // long iteration loop. UC_CharacterViewer unloads or the GL context is
                // recycled in that case; viewer.GetCurrentShapeVertexCounts() goes back to
                // empty; ApplyBodySlide silently no-ops (its _cachedBodyMeshes.Count == 0
                // early-return path); the evaluator returns failed measurements for every
                // name; and the cache write below records all-null values for the rest of
                // missing. The blitz-fast "scan completion" the user sees after tab-switch
                // is the loop running at memory-write speed against a phantom viewer.
                //
                // Bail cleanly: don't write garbage to cache, don't persist (cancellation
                // path skips PersistMeasurementCacheToDisk), preserve the real measurements
                // we got from entries scanned before the unload. User returns to the editor
                // tab, re-clicks Scan All Presets, and the remaining entries pick up where
                // we left off (they're still in `missing` from this run's POV; on the next
                // scan they're still missing-by-completeness-check, so they get scanned).
                if (viewer.GetCurrentShapeVertexCounts().Count == 0)
                {
                    _logger?.LogMessage(
                        $"BodyTypeProfile scan: viewer mesh is no longer loaded after {done} of "
                        + $"{missing.Count} entry/entries processed. Typical cause: user navigated "
                        + "off the editor tab during the scan, unloading the GL context. "
                        + "Aborting to preserve cached values for entries already scanned. "
                        + "Return to the editor tab and re-run Scan All Presets to complete the "
                        + $"remaining {missing.Count - done} entry/entries.");
                    ScanStatus = $"Aborted at {done}/{missing.Count} — viewer mesh unloaded "
                                 + "(likely tab switch). Stay on the editor tab and re-run.";
                    // Trigger cancellation so the finally block + the outer
                    // !ct.IsCancellationRequested gate skip the persist call. The good
                    // entries (real measurements from the slow phase) stay in the in-memory
                    // cache and will be picked up on the next scan or session restart.
                    _scanCts?.Cancel();
                    break;
                }
                bool isPartialFill = namesAllowlist != null;
                ScanStatus = (isPartialFill
                                ? $"Filling {done + 1}/{missing.Count}: {model.Label} @ {weight} ({namesAllowlist!.Count} measurement{(namesAllowlist.Count == 1 ? "" : "s")})"
                                : $"Scanning {done + 1}/{missing.Count}: {model.Label} @ {weight}")
                             + (reused > 0 ? $" ({reused} cached)" : "");

                // Per-iteration diagnostic: snapshot viewer state right before the
                // ApplyBodySlide so we can see whether the call entered the "queued
                // for later commit" branch or actually deformed.
                bool preIsSceneReady = false;
                int preNpcWeight = -1;
                int preCachedMeshCount = -1;
                if (VerboseScan)
                {
                    try { preIsSceneReady = viewer.IsSceneReady; } catch { }
                    try { preNpcWeight = viewer.NpcWeight; } catch { }
                    try { preCachedMeshCount = viewer.GetCurrentShapeVertexCounts().Count; } catch { }
                }

                viewer.ApplyBodySlide(model, weight);
                // Yield BELOW DispatcherPriority.Render so WPF actually paints the
                // progress-bar update before the next iteration. Task.Yield posts at
                // Normal (9), which preempts Render (7) — that meant the loop ran
                // back-to-back without ever rendering, freezing the UI for the whole
                // scan and only repainting once at the end. Background (4) is below
                // Render, so the dispatcher must drain Render before resuming us.
                await Dispatcher.Yield(DispatcherPriority.Background);

                // One yield is not enough when the preset was only QUEUED (host: scene not yet
                // committed; viewer: scene mid-rebuild): measuring then reads whatever mesh was there
                // before. That is how the first rows of a scan could store the previous preset's (or
                // the preview's) values -- e.g. identical band volumes at weights 0 and 25. Wait until
                // the meshes actually carry this preset; a row that never gets there is skipped
                // (left uncached, so the next scan retries it) rather than stored stale.
                if (!await viewer.WaitForBodySlideAppliedAsync(model, weight, ct))
                {
                    if (ct.IsCancellationRequested) break;
                    staleSkipped++;
                    _logger?.LogMessage($"BodyTypeProfile scan: '{model.Label}' @ {weight} was not applied to the viewer "
                        + "in time (scene busy); skipped, left uncached for the next scan.");
                    ScanProgressPercent = ((done + staleSkipped) * 100) / missing.Count;
                    continue;
                }

                // Pass the iteration's gender so RuleGender-filtered rules behave correctly
                // (Male-only rules only fire on male presets, etc.). On the partial-fill
                // path, restrict measurement evaluation to the names this entry is missing
                // and skip rules entirely (the post-scan RebuildScanResultsFromCache pass
                // re-derives descriptors from the full cache, so evaluating rules with a
                // partial measurement set would just throw away the work). The external seed
                // (this preset's live-derived slider labels + stored manual/library
                // annotations at this weight) only affects the discarded result.Descriptors
                // here — descriptors are re-derived post-scan with the same seed — but keeps
                // the VerboseScan ruleMatches diagnostic below in agreement with that
                // re-derivation.
                var result = BodySlideMeasurementEvaluator.Evaluate(
                    viewer, profileModel,
                    includeDrafts: true,
                    evaluationGender: gender,
                    measurementNamesAllowlist: namesAllowlist,
                    skipRules: isPartialFill,
                    resolvedRegions: resolvedRegionsByWeight != null
                        && resolvedRegionsByWeight.TryGetValue(weight, out var rrForWeight) ? rrForWeight : null,
                    externalDescriptors: BodySlideMeasurementEvaluator.CollectExternalDescriptors(model, weight),
                    sliders: SliderSample.For(model, weight));

                if (VerboseScan)
                {
                    // Dump key measurements + viewer state so we can correlate scan
                    // output with CSV exports and detect deformation issues at extreme
                    // weights. Keys chosen to cover the most commonly-misbehaving rules:
                    // Cup/Chest (cp), ExtremeShape:Waist (wh), ChestSag (csr), Arms (att),
                    // Belly/Shape Apple gate (bp), Hips (hpt), waist_width raw, hip_width.
                    string FmtMeas(string key)
                    {
                        if (result.Measurements.TryGetValue(key, out var v))
                            return v.ToString("F3", System.Globalization.CultureInfo.InvariantCulture);
                        if (result.FailedMeasurements.TryGetValue(key, out var why))
                            return "FAIL(" + why + ")";
                        return "—";
                    }
                    int postNpcWeight = -1;
                    bool postIsSceneReady = false;
                    try { postNpcWeight = viewer.NpcWeight; } catch { }
                    try { postIsSceneReady = viewer.IsSceneReady; } catch { }
                    _logger?.LogMessage($"BodyTypeProfile scan iter [{done + 1}/{missing.Count}] '{model.Label}'@W{weight}: "
                        + $"pre(sceneReady={preIsSceneReady},npcW={preNpcWeight},cachedMeshes={preCachedMeshCount}) "
                        + $"post(sceneReady={postIsSceneReady},npcW={postNpcWeight}) "
                        + $"cp={FmtMeas("chest_projection")} wh={FmtMeas("waist_to_hip")} "
                        + $"csr={FmtMeas("chest_sag_ratio")} att={FmtMeas("arm_thickness_to_torso")} "
                        + $"bp={FmtMeas("belly_projection")} hpt={FmtMeas("hip_to_torso")} "
                        + $"ww={FmtMeas("waist_width")} hipW={FmtMeas("hip_width")} "
                        + $"meas={result.Measurements.Count} failed={result.FailedMeasurements.Count} "
                        + $"topoMismatch={result.TopologyMismatch} ruleMatches={result.Descriptors.Count}");
                }

                StoreScanResult(model, gender, weight, namesAllowlist, result);

                if (firstMeasSnapshot == null)
                {
                    firstMeasSnapshot = new Dictionary<string, float>(result.Measurements);
                    firstLabel = $"{model.Label}@W{weight}";
                    if (VerboseScan)
                    {
                        _logger?.LogMessage($"BodyTypeProfile scan diag: first iter '{firstLabel}' → measurements={result.Measurements.Count}, failed={result.FailedMeasurements.Count}, rule matches={result.Descriptors.Count}, topologyMismatch={result.TopologyMismatch}");
                    }
                }
                lastMeasSnapshot = new Dictionary<string, float>(result.Measurements);
                lastLabel = $"{model.Label}@W{weight}";

                done++;
                ScanProgressPercent = ((done + staleSkipped) * 100) / missing.Count;
            }

            if (VerboseScan && firstMeasSnapshot != null && lastMeasSnapshot != null)
            {
                bool identical = firstMeasSnapshot.Count == lastMeasSnapshot.Count
                    && firstMeasSnapshot.All(kv => lastMeasSnapshot.TryGetValue(kv.Key, out var v) && Math.Abs(v - kv.Value) < 1e-4f);
                string firstSample = string.Join(", ", firstMeasSnapshot.Take(5).Select(kv => $"{kv.Key}={kv.Value:F3}"));
                string lastSample = string.Join(", ", lastMeasSnapshot.Take(5).Select(kv => $"{kv.Key}={kv.Value:F3}"));
                if (identical)
                {
                    _logger?.LogMessage($"BodyTypeProfile scan diag: FIRST and LAST measurements IDENTICAL across {done} evaluations — mesh not re-deforming. Sample: {firstSample}");
                }
                else
                {
                    _logger?.LogMessage($"BodyTypeProfile scan diag: first '{firstLabel}' vs last '{lastLabel}' differ. First: {firstSample}. Last: {lastSample}");
                }
            }

            // Restore the user's previously-loaded preset so the viewer isn't parked on a
            // random scan target when the run finishes.
            // (The headless path never moved the viewer.)
            if (headlessScan == null && savedPreset?.AssociatedModel != null)
            {
                viewer.ApplyBodySlide(savedPreset.AssociatedModel, savedWeight);
            }

            if (ct.IsCancellationRequested)
            {
                ScanStatus = $"Scan cancelled at {done}/{missing.Count}.";
                // Even on cancel, derive descriptors for whatever we did populate so the
                // partial scan is visible in the Match Presets list.
                profile.RebuildScanResultsFromCache(profileModel, includeDrafts: true);
            }
            else
            {
                profile.RebuildScanResultsFromCache(profileModel, includeDrafts: true);
                int withMatches = profile.ScanResults.Count(kv => kv.Value.Count > 0);
                int empty = profile.ScanResults.Count - withMatches;
                ScanStatus = reused > 0
                    ? $"Scan complete: {done} evaluated, {reused} cached. {withMatches} with matches, {empty} empty."
                    : $"Scan complete: {done} evaluations across {targets.Count} preset(s). {withMatches} with matches, {empty} empty.";
                if (staleSkipped > 0)
                    ScanStatus += $" {staleSkipped} slice(s) skipped (viewer busy) -- run the scan again to fill them.";
                if (VerboseScan)
                {
                    _logger?.LogMessage($"BodyTypeProfile scan summary: {withMatches} (preset, weight) combos produced ≥1 match; {empty} produced none.");
                }
                profile.ScanResultsStale = false;
                MarkScanCurrent(profile, onlySlices != null);
                if (onlySlices != null)
                {
                    ScanStatus = $"Worklist scan complete: {done} evaluated, {reused} cached ({total} worklist slice(s))."
                        + (profile.MeasurementCacheStale ? " Slices outside the worklist are still out of date." : "");
                }
            }
            RebuildWeightFilterOptions();
            RefreshMatchingPresets();
            profile.RefreshSelectedNodeMatchingPresets();
            // Persist the freshly-populated cache to disk so the next session can hydrate
            // it instead of rescanning. Skipped on the cancellation path (ct.IsCancellationRequested
            // would have broken out of the loop earlier) — partial scans don't write back.
            if (!ct.IsCancellationRequested)
            {
                PersistMeasurementCacheToDisk(profile);
            }
            RefreshCacheStatusSummary();
        }
        catch (Exception ex)
        {
            _logger?.LogError("BodyTypeProfile scan failed: " + ExceptionLogger.GetExceptionStack(ex));
            ScanStatus = "Scan failed (see log).";
        }
        finally
        {
            IsScanning = false;
            _scanCts?.Dispose();
            _scanCts = null;
        }
    }

    /// <summary>Disk-cache hydration: loads the on-disk measurement cache for
    /// <paramref name="profile"/> and populates its in-memory <c>MeasurementCache</c> with
    /// entries from the snapshot matching the profile's current <c>BodyTypeName</c>. The
    /// snapshot's BodyMeshHash is recorded for later viewer-state validation. Per-measurement
    /// fingerprints validate each value at load time — only measurements whose definition +
    /// dependent key vertices are unchanged since the entry was scanned are copied in;
    /// others are dropped (and the next scan refills them). PresetSliderHash validation
    /// happens later in <see cref="RunScanAsync"/> once preset slider data is in scope.
    /// <para>Idempotent: skips entries that already exist in <c>MeasurementCache</c> so a
    /// re-entry doesn't clobber in-flight scan state. Silent on failure (returns without
    /// touching state) — losing the cache costs one rescan, never a hard error.</para></summary>
    private void HydrateMeasurementCacheFromDisk(VM_BodyTypeProfile profile)
    {
        if (profile == null) return;
        if (string.IsNullOrEmpty(profile.Id)) return;
        if (_paths == null) return;

        // Prefer the human-readable filename. Fall back to the legacy Guid-based name so
        // caches written before the rename get located + migrated on next save. We don't
        // delete the legacy file here — the migration delete happens on the next successful
        // persist, paired with the new-name write, so an aborted session doesn't leave us
        // with neither file.
        string path = System.IO.Path.Combine(
            _paths.MeasurementCacheDirPath,
            MeasurementCacheStore.FilenameFor(profile.Name, profile.BodyTypeName, profile.Id));
        if (!System.IO.File.Exists(path))
        {
            string legacyPath = System.IO.Path.Combine(
                _paths.MeasurementCacheDirPath,
                MeasurementCacheStore.LegacyFilenameFor(profile.Id));
            if (System.IO.File.Exists(legacyPath))
            {
                _logger?.LogMessage(
                    $"MeasurementCache: loading from legacy filename '{System.IO.Path.GetFileName(legacyPath)}'; "
                    + $"next save will write '{System.IO.Path.GetFileName(path)}' and remove the legacy file.");
                path = legacyPath;
            }
        }
        var data = MeasurementCacheStore.Load(path, _logger != null ? _logger.LogMessage : null);

        var shapeName = profile.BodyTypeName?.Trim() ?? "";
        if (shapeName.Length == 0) return;
        if (!data.MeshSnapshots.TryGetValue(shapeName, out var snapshot) || snapshot == null) return;

        var profileModel = profile.DumpToModel();
        var currentFps = MeasurementCacheStore.ComputeAllMeasurementFingerprints(
            profileModel.Measurements, profileModel.KeyVertices, profileModel.Regions);

        int hydrated = 0, skippedStaleFp = 0;
        foreach (var entry in snapshot.Entries)
        {
            if (entry == null) continue;
            var key = entry.MakeKey();
            if (profile.MeasurementCache.ContainsKey(key)) continue;

            var memEntry = new VM_BodyTypeProfile.MeasurementCacheEntry
            {
                TopologyMismatch = entry.TopologyMismatch,
                PresetSliderHash = entry.PresetSliderHash ?? "",
            };
            if (entry.Measurements != null)
            {
                foreach (var kvp in entry.Measurements)
                {
                    var name = kvp.Key;
                    var cm = kvp.Value;
                    if (cm == null) continue;
                    if (!currentFps.TryGetValue(name, out var currentFp))
                    {
                        // Measurement no longer defined on the profile — drop the cached
                        // value silently; if the user re-adds the measurement we'll pick
                        // it up again on the next save round-trip.
                        continue;
                    }
                    if (!string.Equals(cm.Fp ?? "", currentFp, System.StringComparison.Ordinal))
                    {
                        // Fingerprint drift (measurement def or dependent KV edited since
                        // the entry was scanned). Drop just this measurement; sibling
                        // measurements in the same entry stay valid.
                        skippedStaleFp++;
                        continue;
                    }
                    memEntry.Measurements[name] = cm.Value;
                    // Record the fingerprint in memory so an in-session edit later in the
                    // session that drifts this measurement's Fp can be detected by the
                    // granular-drop pass at scan start. Without this the in-memory entry
                    // would have measurements but no associated Fp, and the granular drop
                    // would conservatively drop them all on first scan (correct, but it
                    // discards the validation work hydrate just did).
                    memEntry.MeasurementFingerprints[name] = currentFp;
                }
            }
            profile.MeasurementCache[key] = memEntry;
            hydrated++;
        }
        profile.LoadedBodyMeshHash = snapshot.BodyMeshHash ?? "";

        // Clear the stale flag: the in-memory cache now reflects the on-disk state, which
        // was validated per-measurement against current KV/Measurement definitions during
        // the loop above. Any subsequent KV / Measurement edit will flip the flag back to
        // true via OnMeasurementCacheInvalidatingChange.
        //
        // The default value of the property is `true` (the legacy "be conservative until
        // proven fresh" stance from before the disk cache existed). Without resetting it
        // here, code paths that gate on the flag — notably OpenMeasurementHistogramAsync,
        // which drives a scan when MeasurementCacheStale is true — would trigger a
        // RunScanAsync on every first-of-session histogram open, defeating the whole
        // point of the disk cache.
        if (hydrated > 0)
        {
            profile.MeasurementCacheStale = false;
            profile.CaptureMeasurementCacheBaseline();
        }

        if (hydrated > 0 || skippedStaleFp > 0)
        {
            _logger?.LogMessage(
                $"MeasurementCache: hydrated {hydrated} entries for profile '{profile.Name}' "
                + $"(shape '{shapeName}') from {path}"
                + (skippedStaleFp > 0 ? $"; dropped {skippedStaleFp} measurement value(s) on fingerprint drift" : ""));
        }
    }

    /// <summary>Disk-cache persist: serializes the profile's in-memory <c>MeasurementCache</c>
    /// to its on-disk file, replacing the snapshot matching the profile's current
    /// <c>BodyTypeName</c>. Other snapshots in the same file (e.g., a dormant BHUNP snapshot
    /// from a previous experiment) are preserved untouched. Writes are atomic via temp-file
    /// + rename, so a mid-write crash can't corrupt the cache.
    /// <para>Captures the current viewer's BodyMeshHash and the current per-measurement
    /// fingerprints into the saved snapshot, so the next session's
    /// <see cref="HydrateMeasurementCacheFromDisk"/> validates against the state we knew was
    /// good at save time.</para></summary>
    /// <param name="overrideBodyMeshHash">When non-empty, used as the snapshot's body-mesh hash
    /// instead of recomputing it from the live viewer. The close-time flush passes the profile's
    /// stored <see cref="VM_BodyTypeProfile.LoadedBodyMeshHash"/> so it can persist without a viewer
    /// (and without stamping an empty hash that would make the next session drop the cache).</param>
    private void PersistMeasurementCacheToDisk(VM_BodyTypeProfile profile, string? overrideBodyMeshHash = null)
    {
        if (profile == null) return;
        if (string.IsNullOrEmpty(profile.Id)) return;
        if (_paths == null) return;

        var shapeName = profile.BodyTypeName?.Trim() ?? "";
        if (shapeName.Length == 0)
        {
            _logger?.LogMessage($"MeasurementCache: not saving profile '{profile.Name}' — no BodyTypeName set.");
            return;
        }
        if (profile.MeasurementCache.Count == 0)
        {
            // Nothing to save and no point littering disk with an empty snapshot. Don't
            // touch any existing file — other snapshots in it stay intact.
            return;
        }

        string path = System.IO.Path.Combine(
            _paths.MeasurementCacheDirPath,
            MeasurementCacheStore.FilenameFor(profile.Name, profile.BodyTypeName, profile.Id));
        string legacyPath = System.IO.Path.Combine(
            _paths.MeasurementCacheDirPath,
            MeasurementCacheStore.LegacyFilenameFor(profile.Id));

        // Read whatever's on disk so other ShapeName snapshots survive this save. Prefer
        // the new-name file; fall back to the legacy Guid-named file so a session that
        // hydrated from the legacy path persists everything (including the dormant
        // snapshots) into the new file rather than starting from scratch.
        string readFrom = System.IO.File.Exists(path)
            ? path
            : (System.IO.File.Exists(legacyPath) ? legacyPath : path);
        var data = MeasurementCacheStore.Load(readFrom, _logger != null ? _logger.LogMessage : null);
        data.ProfileId = profile.Id;

        var profileModel = profile.DumpToModel();
        var currentFps = MeasurementCacheStore.ComputeAllMeasurementFingerprints(
            profileModel.Measurements, profileModel.KeyVertices, profileModel.Regions);

        var bodyMeshHash = !string.IsNullOrEmpty(overrideBodyMeshHash)
            ? overrideBodyMeshHash!
            : MeasurementCacheStore.ComputeBodyMeshHash(CharacterViewer?.GetCurrentShapeVertexCounts(), profileModel);
        // No measured shape loaded (e.g. a scan that filled everything from the cache with no preview
        // NPC in the viewer): the live hash is empty and says nothing about the body the entries were
        // measured on. Keep the hash they were validated under -- stamping an empty one would make the
        // next session drop the whole cache.
        if (string.IsNullOrEmpty(bodyMeshHash)) bodyMeshHash = profile.LoadedBodyMeshHash ?? "";

        var snapshot = new MeshSnapshot
        {
            BodyMeshHash = bodyMeshHash,
            LastUsedUtc = System.DateTime.UtcNow,
            MeasurementFingerprints = currentFps,
            Entries = new System.Collections.Generic.List<CachedEntry>(profile.MeasurementCache.Count),
        };

        foreach (var kvp in profile.MeasurementCache)
        {
            var (label, gender, weight) = kvp.Key;
            var memEntry = kvp.Value;
            if (memEntry == null) continue;
            var cached = new CachedEntry
            {
                PresetLabel = label ?? "",
                Gender = gender,
                Weight = weight,
                PresetSliderHash = memEntry.PresetSliderHash ?? "",
                TopologyMismatch = memEntry.TopologyMismatch,
            };
            foreach (var mkv in memEntry.Measurements)
            {
                var name = mkv.Key;
                if (string.IsNullOrEmpty(name)) continue;
                // A disabled (or deleted) measurement has no current fingerprint: leave its value out of
                // the file. Hydrate would drop it anyway; skipping it here is what reclaims the disk space.
                if (!currentFps.ContainsKey(name)) continue;
                // Tag the value with the fingerprint it was actually computed under (stored per
                // measurement at scan time), NOT the current definition's. The cache can legitimately
                // hold a value whose definition was edited but not yet rescanned (MeasurementCacheStale
                // is set, but the persist still runs on close / for other shapes). Stamping such a
                // value as "current" would make the next session's hydrate trust an outdated number;
                // keeping its original fingerprint lets hydrate detect the drift and drop it. Empty
                // when no fingerprint was tracked (legacy entry) → hydrate drops it conservatively.
                if (!memEntry.MeasurementFingerprints.TryGetValue(name, out var fp)) fp = "";
                cached.Measurements[name] = new CachedMeasurement { Value = mkv.Value, Fp = fp };
            }
            snapshot.Entries.Add(cached);
        }

        data.MeshSnapshots[shapeName] = snapshot;
        profile.LoadedBodyMeshHash = bodyMeshHash;

        if (MeasurementCacheStore.Save(data, path, _logger != null ? _logger.LogMessage : null))
        {
            profile.MeasurementCacheDirty = false;
            _logger?.LogMessage(
                $"MeasurementCache: saved {snapshot.Entries.Count} entries for profile '{profile.Name}' "
                + $"(shape '{shapeName}') to {path}");
            // Migration step: if we just successfully wrote to the new-name path AND a
            // legacy Guid-named file still exists at a different path, delete the legacy
            // file. Paired with the new-name write rather than done eagerly so we only
            // remove the legacy file once the new file is durably on disk — an aborted
            // save can't leave us with neither.
            if (!string.Equals(path, legacyPath, System.StringComparison.OrdinalIgnoreCase)
                && System.IO.File.Exists(legacyPath))
            {
                try
                {
                    System.IO.File.Delete(legacyPath);
                    _logger?.LogMessage($"MeasurementCache: removed legacy filename '{System.IO.Path.GetFileName(legacyPath)}' after migrating to '{System.IO.Path.GetFileName(path)}'.");
                }
                catch (System.Exception ex)
                {
                    _logger?.LogMessage($"MeasurementCache: could not delete legacy file '{legacyPath}': {ex.Message}. Safe to delete manually.");
                }
            }
        }
    }

    private void OnApplicationExit(object sender, System.Windows.ExitEventArgs e) => FlushDirtyMeasurementCaches();

    /// <summary>Writes every profile whose in-memory cache is dirty — i.e. mutated by a rename that
    /// no scan re-persisted (see <see cref="VM_BodyTypeProfile.MeasurementCacheDirty"/>) — to disk.
    /// Persists with the profile's stored body-mesh hash so it's safe with no live viewer; a profile
    /// with no stored hash is skipped (persisting an empty hash would make the next session drop the
    /// cache). Invoked on application exit so a rename-then-close-without-scan isn't lost.</summary>
    internal void FlushDirtyMeasurementCaches()
    {
        foreach (var profile in Profiles)
        {
            if (profile == null) continue;
            if (!profile.MeasurementCacheDirty) continue;
            if (profile.MeasurementCache.Count == 0) { profile.MeasurementCacheDirty = false; continue; }
            if (string.IsNullOrEmpty(profile.LoadedBodyMeshHash))
            {
                _logger?.LogMessage(
                    $"MeasurementCache: skipped close-time flush for '{profile.Name}' — no stored "
                    + "body-mesh hash to persist under (rename not saved; re-scan to persist it).");
                continue;
            }
            try
            {
                PersistMeasurementCacheToDisk(profile, profile.LoadedBodyMeshHash);
            }
            catch (System.Exception ex)
            {
                _logger?.LogMessage($"MeasurementCache: close-time flush failed for '{profile.Name}': {ex.Message}");
            }
        }
    }

    /// <summary>Refreshes <see cref="CacheStatusSummary"/> + <see cref="HasCacheForActiveProfile"/>
    /// from the on-disk cache file for the active profile. Called after profile select,
    /// scan completion, and purge so the Match Presets footer reflects current cache state.
    /// Reads the cache file (cheap — just metadata, no entry payload deserialization tax
    /// since the small per-snapshot fields are parsed alongside entries anyway), so users
    /// see "N entries on disk" not "N entries in memory" — the on-disk count is the
    /// "will-survive-restart" number, which is the user-meaningful one.</summary>
    private void RefreshCacheStatusSummary()
    {
        var profile = SelectedProfile;
        if (profile == null || string.IsNullOrEmpty(profile.Id) || _paths == null)
        {
            CacheStatusSummary = "";
            HasCacheForActiveProfile = false;
            return;
        }
        string path = System.IO.Path.Combine(
            _paths.MeasurementCacheDirPath,
            MeasurementCacheStore.FilenameFor(profile.Name, profile.BodyTypeName, profile.Id));
        if (!System.IO.File.Exists(path))
        {
            // Fall back to the legacy Guid-based filename for the pre-rename case so the
            // status line shows real entry counts before the next save migrates the file.
            string legacyPath = System.IO.Path.Combine(
                _paths.MeasurementCacheDirPath,
                MeasurementCacheStore.LegacyFilenameFor(profile.Id));
            if (System.IO.File.Exists(legacyPath))
            {
                path = legacyPath;
            }
            else
            {
                CacheStatusSummary = "Cache: none on disk for this profile.";
                HasCacheForActiveProfile = false;
                return;
            }
        }
        var data = MeasurementCacheStore.Load(path, null);
        var shape = profile.BodyTypeName?.Trim() ?? "";
        if (string.IsNullOrEmpty(shape) || !data.MeshSnapshots.TryGetValue(shape, out var snap) || snap == null)
        {
            int otherCount = data.MeshSnapshots.Count;
            CacheStatusSummary = otherCount > 0
                ? $"Cache: no snapshot for shape '{shape}'. {otherCount} other snapshot(s) on disk for this profile."
                : "Cache: empty file on disk.";
            HasCacheForActiveProfile = false;
            return;
        }
        int entryCount = snap.Entries?.Count ?? 0;
        string lastUsed = snap.LastUsedUtc.ToLocalTime().ToString("yyyy-MM-dd");
        int otherSnapshots = data.MeshSnapshots.Count - 1;
        string suffix = otherSnapshots > 0 ? $"  (+{otherSnapshots} other snapshot(s) on disk)" : "";
        CacheStatusSummary = $"Cache: {shape} · {entryCount:N0} entries · last used {lastUsed}{suffix}";
        HasCacheForActiveProfile = entryCount > 0;
    }

    /// <summary>Drops the cached <see cref="MeshSnapshot"/> matching <paramref name="shapeName"/>
    /// from <paramref name="profile"/>'s on-disk cache file. Other snapshots in the same
    /// file are preserved. Used by the cache-management UI's "purge" button. If the snapshot
    /// is the one currently in memory, the in-memory cache is also cleared so subsequent
    /// scans start fresh.</summary>
    public void PurgeMeshSnapshot(VM_BodyTypeProfile profile, string shapeName)
    {
        if (profile == null || string.IsNullOrEmpty(profile.Id) || string.IsNullOrEmpty(shapeName)) return;
        if (_paths == null) return;

        string path = System.IO.Path.Combine(
            _paths.MeasurementCacheDirPath,
            MeasurementCacheStore.FilenameFor(profile.Name, profile.BodyTypeName, profile.Id));
        string legacyPath = System.IO.Path.Combine(
            _paths.MeasurementCacheDirPath,
            MeasurementCacheStore.LegacyFilenameFor(profile.Id));
        // Read from whichever exists (prefer new-name; fall back to legacy).
        string readFrom = System.IO.File.Exists(path)
            ? path
            : (System.IO.File.Exists(legacyPath) ? legacyPath : path);
        var data = MeasurementCacheStore.Load(readFrom, _logger != null ? _logger.LogMessage : null);
        if (!data.MeshSnapshots.Remove(shapeName)) return;

        if (data.MeshSnapshots.Count == 0)
        {
            // No snapshots left — delete BOTH possible files rather than leaving an empty
            // one (covers the still-on-legacy-filename case too).
            try { if (System.IO.File.Exists(path)) System.IO.File.Delete(path); } catch { /* best effort */ }
            try { if (System.IO.File.Exists(legacyPath)) System.IO.File.Delete(legacyPath); } catch { /* best effort */ }
        }
        else
        {
            // Always write back to the new-name path; the migration delete on the legacy
            // file fires inside PersistMeasurementCacheToDisk's success branch, but for the
            // purge path we replicate it here since we're saving directly via the store.
            MeasurementCacheStore.Save(data, path, _logger != null ? _logger.LogMessage : null);
            if (!string.Equals(path, legacyPath, System.StringComparison.OrdinalIgnoreCase)
                && System.IO.File.Exists(legacyPath))
            {
                try { System.IO.File.Delete(legacyPath); } catch { /* best effort */ }
            }
        }

        // If we just purged the snapshot the in-memory cache was hydrated from, blow the
        // in-memory cache away too so a subsequent scan doesn't write stale data back.
        var currentShape = profile.BodyTypeName?.Trim() ?? "";
        if (string.Equals(currentShape, shapeName, System.StringComparison.Ordinal))
        {
            profile.MeasurementCache.Clear();
            profile.LoadedBodyMeshHash = "";
            profile.MeasurementCacheStale = true;
            profile.ClearMeasurementCacheBaseline();
            profile.ScanResults.Clear();
            profile.SeedDescriptors.Clear();
            profile.ScanResultsStale = true;
            ScanCacheStale = true;
        }
        _logger?.LogMessage($"MeasurementCache: purged snapshot '{shapeName}' from profile '{profile.Name}'.");
    }

    /// <summary>Rebuilds <see cref="MatchingPresets"/> from the current profile's scan cache
    /// filtered by the current <see cref="DescriptorFilter"/> selection AND the current
    /// <see cref="WeightFilterOptions"/> selection. Called from the filter's Header
    /// subscription, the weight-option IsSelected subscription, and <see cref="RunScanAsync"/>.
    /// Empty descriptor selection = include every scanned (preset, weight). Empty weight
    /// selection = no rows (user filtered everything out).
    /// Emits one row per (preset, weight) so keyboard navigation iterates each conforming
    /// weight for each preset in a predictable order.
    /// <para>When <see cref="ScoreSortMode"/> is enabled AND exactly one descriptor value is
    /// selected, each row is also scored against the rule(s) for that descriptor and the
    /// list is re-sorted by score (descending). See <see cref="ScoreRuleAgainstMeasurements"/>
    /// for the per-rule margin computation.</para></summary>
    public void RefreshMatchingPresets()
    {
        var previouslySelected = SelectedMatchRow;
        MatchingPresets.Clear();
        var profile = SelectedProfile;
        if (profile == null) return;
        if (profile.ScanResults.Count == 0) return;

        var filterSelection = DescriptorFilter?.DumpToHashSet() ?? new HashSet<BodyShapeDescriptor.LabelSignature>();
        var filterMode = DescriptorFilter?.MatchMode ?? DescriptorMatchMode.All;
        var selectionKeys = filterSelection.Select(s => (s.Category, s.Value)).ToHashSet();

        var allowedWeights = WeightFilterOptions
            .Where(o => o.IsSelected)
            .Select(o => o.Weight)
            .ToHashSet();
        // If the user has the weight filter collection but none are ticked, show nothing.
        // If the collection is empty (no scan yet), allowedWeights is empty and the loop
        // short-circuits below anyway.
        bool weightFilterActive = WeightFilterOptions.Count > 0;

        var excluded = GetExcludedPresetKeys();
        var ordered = profile.ScanResults
            .Where(kv => !excluded.Contains((kv.Key.PresetLabel, kv.Key.Gender)))
            .OrderBy(kv => kv.Key.Gender)
            .ThenBy(kv => kv.Key.PresetLabel, StringComparer.OrdinalIgnoreCase)
            .ThenBy(kv => kv.Key.Weight);

        // Stage rows in a list first so a score-based re-sort can replace the default order
        // before we publish to the ObservableCollection. Adding incrementally and then
        // re-ordering in-place would fire one CollectionChanged per row, which the ListBox
        // would render through visibly.
        var nameFilter = MatchPresetNameFilter?.Trim() ?? "";
        var staged = new List<VM_PresetScanRow>();
        foreach (var kv in ordered)
        {
            if (weightFilterActive && !allowedWeights.Contains(kv.Key.Weight)) continue;
            // Filter and display on classifier output PLUS the slider / manual seeds: seeds are
            // never emitted by the classifier, so a slider-only Category (BellyMorph) would
            // otherwise only ever match its default value.
            var matches = profile.GetMatchesWithSeeds(kv.Key, kv.Value);
            if (!DescriptorFilterAccepts(matches, selectionKeys, filterMode)) continue;
            // Name-substring filter. Applied here (pre-scoring, pre-sort) so the score
            // passes don't touch rows the user won't see anyway. Case-insensitive ordinal —
            // matches what the user types regardless of preset-author capitalization, and
            // avoids the culture-aware comparison cost for what's a per-keystroke filter.
            if (nameFilter.Length > 0
                && (kv.Key.PresetLabel == null
                    || kv.Key.PresetLabel.IndexOf(nameFilter, StringComparison.OrdinalIgnoreCase) < 0))
                continue;
            staged.Add(new VM_PresetScanRow(kv.Key.PresetLabel, kv.Key.Gender, kv.Key.Weight, matches));
        }

        // MeasurementValue sort is independent of the descriptor filter — the row is scored
        // by reading the selected measurement's cached value directly, regardless of which
        // descriptors (if any) are checked. Handled before the rule-margin path so the two
        // don't interact.
        if (ScoreSortMode == MarginScoreMode.MeasurementValue
            && !string.IsNullOrEmpty(SelectedMeasurementForSort))
        {
            string measurementName = SelectedMeasurementForSort!;
            foreach (var row in staged)
            {
                if (!profile.MeasurementCache.TryGetValue(
                        (row.PresetLabel, row.Gender, row.Weight), out var entry))
                    continue;
                if (!entry.Measurements.TryGetValue(measurementName, out var vBox) || !vBox.HasValue)
                    continue;
                row.Score = vBox.Value;
                row.ScoreDisplay = FormatScore(vBox.Value, MarginScoreMode.MeasurementValue);
            }

            staged = staged
                .OrderByDescending(r => r.Score.HasValue)
                .ThenByDescending(r => r.Score ?? 0.0)
                .ThenBy(r => r.Gender)
                .ThenBy(r => r.PresetLabel, StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.Weight)
                .ToList();

            AssignRowReadouts(profile, staged);
            foreach (var row in staged) MatchingPresets.Add(row);

            if (previouslySelected != null)
            {
                foreach (var row in MatchingPresets)
                {
                    if (row.Weight == previouslySelected.Weight
                        && row.Gender == previouslySelected.Gender
                        && string.Equals(row.PresetLabel, previouslySelected.PresetLabel, StringComparison.Ordinal))
                    {
                        SelectedMatchRow = row;
                        return;
                    }
                }
            }
            return;
        }

        // Score-based sort only applies when exactly one descriptor value is selected — with
        // 0 or 2+ there's no single rule to project onto, so we leave the default sort alone
        // rather than picking an arbitrary descriptor. Similarity modes additionally require
        // a non-empty SimilarityTarget; without one there's no second rule to score against,
        // so we treat the mode as Off for this refresh.
        bool isSimilarity = ScoreSortMode.IsSimilarity();
        bool scoringActive = ScoreSortMode != MarginScoreMode.Off
                             && selectionKeys.Count == 1
                             && (!isSimilarity || !string.IsNullOrEmpty(SimilarityTarget));
        if (scoringActive)
        {
            var (cat, val) = selectionKeys.First();
            // Similarity modes score against the user-picked target value in the same
            // category rather than the filter's own value; the rest of the scoring pipeline
            // is identical, so we just swap the row-target name before picking matchingRules.
            // The metric (σ vs %) is recovered via SimilarityBaseMode for the Similarity
            // variants so ScoreRuleAgainstMeasurements / FormatScore receive the underlying
            // enum value they already understand.
            string scoredValue = isSimilarity ? SimilarityTarget! : val;
            MarginScoreMode scoringMetric = isSimilarity ? ScoreSortMode.SimilarityBaseMode() : ScoreSortMode;
            var matchingRules = profile.Rules
                .Where(r => string.Equals(r.DescriptorCategory, cat, StringComparison.Ordinal)
                         && string.Equals(r.DescriptorValue, scoredValue, StringComparison.Ordinal))
                .ToList();
            // Sibling rules = same Category, any Value. Used for the per-row near-miss
            // tooltip ("you matched Pear but you're close to Rectangle"). Includes the
            // selected value's own rules so the tooltip line for the selected value lines
            // up with the badge score — caller doesn't have to special-case the selected
            // value to know it's the row's primary score.
            var siblingRules = profile.Rules
                .Where(r => string.Equals(r.DescriptorCategory, cat, StringComparison.Ordinal))
                .ToList();
            // Per-Category defaults (BodyTypeProfile.DefaultDescriptorValuesByCategory). A
            // value that is its Category's default is scorable even with no rule of its own:
            // the scorer synthesizes the default's margin as the negation of every sibling
            // rule (see ScoreCategoryDefault). So the gate is "has rules OR is the default",
            // not just "has rules" — otherwise the (typically largest) default-assigned
            // population would sit unscored at the bottom of the list.
            var defaultsByCategory = profile.GetDefaultValuesByCategory();
            bool scoredValueIsDefault = defaultsByCategory.TryGetValue(cat, out var categoryDefault)
                                        && string.Equals(categoryDefault, scoredValue, StringComparison.Ordinal);
            if (matchingRules.Count > 0 || (scoredValueIsDefault && siblingRules.Count > 0))
            {
                // Std-dev normalization needs population statistics across the full cache.
                // Compute once per refresh (not per row) so the cost is O(presets × names)
                // rather than O(rows × presets × names). Pass siblingRules (a superset of
                // matchingRules) so sibling-score normalization uses the same sigmas as the
                // primary score — otherwise σ values per measurement would shift between
                // badge and tooltip whenever a sibling rule references a measurement the
                // primary rule doesn't. The default's own score is built from those same
                // siblings, so it needs no extra names.
                Dictionary<string, double> stdDevs = null;
                if (scoringMetric == MarginScoreMode.StdDevNormalized)
                    stdDevs = ComputePopulationStdDevs(profile, siblingRules, defaultsByCategory);

                // Snapshot of every rule on the profile, for DescriptorRef tunneling inside
                // the scorer — an aggregator rule (e.g. Build) is scored via the rules of the
                // descriptor it references, which can live in any category, not just the
                // filtered one.
                var allRules = profile.Rules.ToList();

                foreach (var row in staged)
                {
                    if (!profile.MeasurementCache.TryGetValue(
                            (row.PresetLabel, row.Gender, row.Weight), out var entry))
                        continue;
                    // Gender-scoped rules only score rows they'd fire for at scan time
                    // (mirrors BodySlideMeasurementEvaluator.FilterEligibleRules) — the
                    // per-value scorer applies the same filter the old per-rule loop did,
                    // and folds in the Category-default margin when the scored value is the
                    // default. viaDefault tells the badge which of the two won so the
                    // number can be labelled honestly (a rule's score is depth inside its
                    // own region; the default's is distance from the nearest rival).
                    // One scoring context per row: the badge and the tooltip share its memo,
                    // so every rule reachable from this Category is scored at most once per
                    // row however many values (and the default's rivals) ask for it. Matters
                    // for reference-heavy Categories like Build, whose values all tunnel into
                    // the same Arms/Belly/ExtremeShape producers.
                    var ctx = new RuleScoreContext();
                    double? best = ScoreDescriptorValue(
                        cat, scoredValue, entry.Measurements, scoringMetric, stdDevs,
                        allRules, defaultsByCategory, row.Gender, ctx, out bool viaDefault);
                    row.Score = best;
                    row.ScoreDisplay = FormatScore(best, scoringMetric, viaDefault);
                }

                // Sort: highest score first, scored rows ahead of unscored ones, ties broken
                // by the default (Gender, PresetLabel, Weight) order so identical-score rows
                // group predictably across re-runs.
                staged = staged
                    .OrderByDescending(r => r.Score.HasValue)
                    .ThenByDescending(r => r.Score ?? 0.0)
                    .ThenBy(r => r.Gender)
                    .ThenBy(r => r.PresetLabel, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(r => r.Weight)
                    .ToList();
            }
        }

        AssignRowReadouts(profile, staged);
        foreach (var row in staged) MatchingPresets.Add(row);

        // Try to re-select the same (preset, gender, weight) row if it still exists so the
        // ListBox selection doesn't jump to row 0 on every filter edit.
        if (previouslySelected != null)
        {
            foreach (var row in MatchingPresets)
            {
                if (row.Weight == previouslySelected.Weight
                    && row.Gender == previouslySelected.Gender
                    && string.Equals(row.PresetLabel, previouslySelected.PresetLabel, StringComparison.Ordinal))
                {
                    SelectedMatchRow = row;
                    return;
                }
            }
        }
    }

    /// <summary>Hands every staged Match Presets row the closures that build its two deferred
    /// readouts: the hover tooltip's per-Category assignment block (see
    /// <see cref="BuildRowDescriptorTooltip"/>) and the inline "Next closest" runner-up shown
    /// beside the score badge (see <see cref="BuildRowClosestAssignment"/>).
    /// <para>Deferred rather than computed here: both readouts score descriptor values, and
    /// the row list is rebuilt on every keystroke of the name filter. The factories run when
    /// the ListBox realizes the row's container, so a virtualized list only ever pays for the
    /// rows on screen, and the profile-wide sigma table is itself deferred behind a memo —
    /// shared by both readouts — that no row touches unless it needs a number.</para></summary>
    private void AssignRowReadouts(VM_BodyTypeProfile profile, List<VM_PresetScanRow> staged)
    {
        if (profile == null || staged == null) return;

        bool includeClosest = ShowMatchPresetClosestAssignment;
        var metric = ResolveClosestAssignmentMetric(ScoreSortMode);
        var allRules = profile.Rules.ToList();
        var defaultsByCategory = profile.GetDefaultValuesByCategory();

        // Subject of the inline "Next closest" readout: the filter's own descriptor value,
        // which (in both Any and All match modes, with exactly one value checked) is the value
        // every surviving row actually carries. So the readout always answers "what would take
        // this row's label away from it".
        // Deliberately NOT the badge's subject in the Similarity modes. There the badge scores
        // the "vs:" target instead, and pointing the rival search at the target makes the
        // readout report the row's own value back at it — filter Belly:Flat vs Chubby names
        // Flat as Chubby's closest rival on every row, which is both obvious and useless. The
        // badge and this readout are different questions ("how close is this row to Chubby?"
        // vs "what is closest to stealing Flat?"), so they take different subjects; only the
        // unit is shared, via ResolveClosestAssignmentMetric.
        // Stays empty when the filter doesn't pin exactly one value, which leaves every row's
        // inline readout blank; the tooltip still covers every Category, so nothing is lost,
        // there is just no one Category to put on the row.
        string closestCategory = "";
        string closestValue = "";
        if (includeClosest)
        {
            var selectionKeys = (DescriptorFilter?.DumpToHashSet()
                                 ?? new HashSet<BodyShapeDescriptor.LabelSignature>())
                .Select(sig => (sig.Category, sig.Value))
                .ToHashSet();
            if (selectionKeys.Count == 1)
            {
                var (cat, val) = selectionKeys.First();
                closestCategory = cat ?? "";
                closestValue = val ?? "";
            }
        }
        bool inlineClosestActive = closestCategory.Length > 0 && closestValue.Length > 0;

        // One sigma table per refresh, shared by every row and built on first demand. Sigma
        // is a population statistic per measurement name, so it's identical across rows —
        // computing it per row would re-walk the whole measurement cache each time. The
        // %-of-threshold metric needs no population statistics at all, so it never pays for
        // the walk.
        Dictionary<string, double> stdDevs = null;
        bool built = false;
        Dictionary<string, double> Sigmas()
        {
            if (!built)
            {
                stdDevs = metric == MarginScoreMode.StdDevNormalized
                    ? ComputeStdDevsForAllRules(profile)
                    : null;
                built = true;
            }
            return stdDevs;
        }

        foreach (var row in staged)
        {
            row.DetailsTooltipFactory = r => BuildRowDescriptorTooltip(
                r, profile, includeClosest, metric, Sigmas, allRules, defaultsByCategory);
            row.ClosestAssignmentFactory = inlineClosestActive
                ? r => BuildRowClosestAssignment(
                    r, profile, closestCategory, closestValue, metric, Sigmas, allRules, defaultsByCategory)
                : null;
        }
    }

    /// <summary>Rebuilds <see cref="SimilarityTargetOptions"/> from the current filter state.
    /// The available targets are every descriptor value in the filter's category that has at
    /// least one rule on the active profile — plus the category's default value, which is
    /// scorable without rules via the synthesized default margin (<see cref="ScoreCategoryDefault"/>)
    /// — minus the filter's own selected value (a "Similarity to self" comparison is a no-op
    /// compared to the existing Match-strength sort, so we exclude it to keep the dropdown short).
    /// <para>The previously-selected target survives the refresh when it's still valid;
    /// otherwise it falls back to the first available option. Called from the filter-change
    /// subscription and the ScoreSortMode property-changed branch so the list tracks both
    /// signals.</para></summary>
    private void RefreshSimilarityTargetOptions()
    {
        var profile = SelectedProfile;
        var filterSelection = DescriptorFilter?.DumpToHashSet() ?? new HashSet<BodyShapeDescriptor.LabelSignature>();
        var selectionKeys = filterSelection.Select(s => (s.Category, s.Value)).ToHashSet();

        SimilarityTargetOptions.Clear();
        if (profile == null || selectionKeys.Count != 1) { SimilarityTarget = null; return; }

        var (cat, selectedVal) = selectionKeys.First();
        // Distinct sibling values, ordinal-sorted for stable display. Excludes the filter's
        // own value because comparing it to itself yields the same scores as the existing
        // Match-strength sort modes.
        // The category default is appended as a candidate even when it has no rule of its
        // own: the scorer gives it a synthesized margin (negation of every sibling rule), so
        // "how close is this Athletic row to falling back to Medium" is a valid question.
        var siblingValues = profile.Rules
            .Where(r => string.Equals(r.DescriptorCategory, cat, StringComparison.Ordinal))
            .Select(r => r.DescriptorValue);
        string categoryDefault = profile.GetDefaultValueForCategory(cat);
        if (!string.IsNullOrEmpty(categoryDefault))
            siblingValues = siblingValues.Append(categoryDefault);
        var siblings = siblingValues
            .Where(v => !string.IsNullOrEmpty(v) && !string.Equals(v, selectedVal, StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(v => v, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var v in siblings) SimilarityTargetOptions.Add(v);

        // Preserve the user's existing pick across a category-preserving refresh (e.g., the
        // user clicks a different *weight* slot but keeps Shape:Hourglass selected). Drop
        // it only when the previous target is no longer in the new list — typical when the
        // filter category itself changes.
        if (string.IsNullOrEmpty(SimilarityTarget) || !siblings.Contains(SimilarityTarget))
        {
            SimilarityTarget = siblings.FirstOrDefault();
        }
    }

    /// <summary>Rebuilds <see cref="MeasurementValueOptions"/> from the active profile's
    /// measurement definitions. Distinct ordinal-sorted names, empty when no profile is
    /// selected. <see cref="SelectedMeasurementForSort"/> survives the refresh when it's
    /// still valid; otherwise falls back to the first option.</summary>
    private void RefreshMeasurementValueOptions()
    {
        MeasurementValueOptions.Clear();
        var profile = SelectedProfile;
        if (profile == null) { SelectedMeasurementForSort = null; return; }

        var names = profile.Measurements
            .Select(m => m?.Name)
            .Where(n => !string.IsNullOrEmpty(n))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var n in names) MeasurementValueOptions.Add(n);

        if (string.IsNullOrEmpty(SelectedMeasurementForSort) || !names.Contains(SelectedMeasurementForSort))
        {
            SelectedMeasurementForSort = names.FirstOrDefault();
        }
    }

    /// <summary>Measurement names that characterize one descriptor (<paramref name="category"/>,
    /// <paramref name="value"/>): the union of every Measurement-kind condition name under the
    /// rules that define it, in encounter order with an ordinal dedupe (so the viewer never draws
    /// the same line twice when several rules share a measurement).
    /// <para>A Category's <i>default</i> value is the case the fallback exists for. The default is
    /// assigned precisely when no sibling rule fires, so it normally carries no rules — and
    /// therefore no measurements — of its own, which left "Show Measurements" and the per-row
    /// readouts blank for it. When the requested value is the Category's default and contributes
    /// nothing itself, this returns the union across every <i>other</i> rule in the Category
    /// instead: those are exactly the measurements whose failure to fire produced the default, so
    /// they are the ones worth showing. This mirrors what the scorer already does with the
    /// default's margin, which it synthesizes from the same sibling rules.</para>
    /// <para>A non-default value with no rules is left empty on purpose — nothing defines it, so
    /// there is nothing to draw. Pass an empty <paramref name="value"/> for a Category-level
    /// request (every rule in the Category), where the fallback is a no-op.</para></summary>
    internal static List<string> CollectDescriptorMeasurementNames(
        IEnumerable<VM_MeasurementRule> allRules,
        string category,
        string value,
        string categoryDefault)
    {
        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (allRules == null || string.IsNullOrEmpty(category)) return names;

        var categoryRules = allRules
            .Where(r => r != null && string.Equals(r.DescriptorCategory, category, StringComparison.Ordinal))
            .ToList();

        if (string.IsNullOrEmpty(value))
        {
            AccumulateMeasurementNames(categoryRules, names, seen);
            return names;
        }

        AccumulateMeasurementNames(
            categoryRules.Where(r => string.Equals(r.DescriptorValue, value, StringComparison.Ordinal)),
            names, seen);

        if (names.Count == 0
            && !string.IsNullOrEmpty(categoryDefault)
            && string.Equals(value, categoryDefault, StringComparison.Ordinal))
        {
            AccumulateMeasurementNames(categoryRules, names, seen);
        }
        return names;
    }

    /// <summary>Appends each Measurement-kind condition's <c>MeasurementName</c> from
    /// <paramref name="rules"/> into <paramref name="names"/>, skipping any already in
    /// <paramref name="seen"/>. DescriptorRef conditions carry no measurement of their own and are
    /// skipped — the overlay does not tunnel into referenced descriptors, matching what the
    /// per-row measurement readouts show.</summary>
    internal static void AccumulateMeasurementNames(
        IEnumerable<VM_MeasurementRule> rules, List<string> names, HashSet<string> seen)
    {
        if (rules == null || names == null || seen == null) return;
        foreach (var rule in rules)
        {
            if (rule?.Groups == null) continue;
            foreach (var g in rule.Groups)
            {
                if (g?.Conditions == null) continue;
                foreach (var c in g.Conditions)
                {
                    if (c == null) continue;
                    if (c.Kind != MeasurementConditionKind.Measurement) continue;
                    var n = c.MeasurementName;
                    if (string.IsNullOrEmpty(n)) continue;
                    if (seen.Add(n)) names.Add(n);
                }
            }
        }
    }

    /// <summary>Pushes the descriptor-derived measurement set into the active profile's
    /// viewer overlay channel when <see cref="ShowMatchPresetMeasurements"/> is on; clears
    /// the channel otherwise. The derivation walks every rule on the profile whose descriptor
    /// is currently checked in <see cref="DescriptorFilter"/>, collects each Measurement-kind
    /// condition's <see cref="VM_MeasurementCondition.MeasurementName"/>, and maps those names
    /// to the matching <see cref="VM_MeasurementDefinition"/> rows (deduplicated by reference).
    /// <para>"Replace" semantics: while the toggle is on the descriptor-derived list owns the
    /// overlay; toggling off restores the Measurements-grid fallback via the empty-list path
    /// in <see cref="VM_BodyTypeProfile.UpdateSelectedMeasurements"/>.</para></summary>
    private void RefreshMatchPresetMeasurementOverlay()
    {
        var profile = SelectedProfile;
        if (profile == null) return;

        if (!ShowMatchPresetMeasurements)
        {
            profile.UpdateSelectedMeasurements(Array.Empty<VM_MeasurementDefinition>());
            return;
        }

        var selectionKeys = DescriptorFilter?.DumpToHashSet()
            ?.Select(s => (s.Category ?? "", s.Value ?? ""))
            .ToHashSet() ?? new HashSet<(string, string)>();
        if (selectionKeys.Count == 0)
        {
            profile.UpdateSelectedMeasurements(Array.Empty<VM_MeasurementDefinition>());
            return;
        }

        // Resolve each checked filter entry on its own rather than making one pass over every
        // rule: CollectDescriptorMeasurementNames' Category-default fallback is a
        // per-(Category, Value) decision, so a single membership test over all rules can't
        // express it. Ordinal dedupe across entries keeps the viewer from drawing the same line
        // twice when several checked descriptors share a measurement.
        var allRules = profile.Rules.ToList();
        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (cat, val) in selectionKeys)
        {
            foreach (var n in CollectDescriptorMeasurementNames(
                         allRules, cat, val, profile.GetDefaultValueForCategory(cat)))
            {
                if (seen.Add(n)) names.Add(n);
            }
        }

        // Map names → MeasurementDefinitions. First match per name (matching the runtime
        // evaluator's first-row-wins policy when the user has duplicate names). Definitions
        // whose name is referenced but no longer exists are silently skipped.
        var byName = new Dictionary<string, VM_MeasurementDefinition>(StringComparer.Ordinal);
        foreach (var def in profile.Measurements)
        {
            if (def == null || string.IsNullOrEmpty(def.Name)) continue;
            if (!byName.ContainsKey(def.Name)) byName[def.Name] = def;
        }

        var picked = new List<VM_MeasurementDefinition>();
        foreach (var n in names)
        {
            if (byName.TryGetValue(n, out var d)) picked.Add(d);
        }

        profile.UpdateSelectedMeasurements(picked);
    }

    /// <summary>Welford-style single-pass std-dev across the profile's
    /// <see cref="VM_BodyTypeProfile.ListedMeasurementCache"/> (hidden-and-disabled presets excluded) for every measurement name that
    /// appears in any continuous (≤, &lt;, ≥, &gt;) condition inside <paramref name="rules"/>
    /// — or inside any rule reachable from them through DescriptorRef conditions, since the
    /// scorer tunnels into referenced rules and their measurements need sigmas from the same
    /// table (a missing name would silently drop that condition to the %-of-threshold
    /// fallback, mixing units within one score). Names referenced only by Equal/NotEqual
    /// conditions are omitted because the scorer skips those — including them would still be
    /// safe, just wasted work.
    /// <para>Std-dev is computed as sample std-dev (n−1 denominator); 0 or fewer than two
    /// samples returns 0.0 which the scorer treats as the fallback signal.</para></summary>
    private static Dictionary<string, double> ComputePopulationStdDevs(
        VM_BodyTypeProfile profile, List<VM_MeasurementRule> rules,
        IReadOnlyDictionary<string, string> defaultsByCategory = null)
    {
        // Eligibility (gender/draft) is deliberately ignored in the closure — a superset only
        // costs a few extra Welford passes, and sigma is a population statistic per
        // measurement name regardless of which rule asked for it.
        var closure = ExpandDescriptorRefClosure(profile, rules, defaultsByCategory);

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rule in closure)
        {
            foreach (var group in rule.Groups)
            {
                foreach (var cond in group.Conditions)
                {
                    if (cond == null) continue;
                    if (cond.Kind != MeasurementConditionKind.Measurement) continue;
                    if (!IsContinuousComparator(cond.Comparator)) continue;
                    if (string.IsNullOrEmpty(cond.MeasurementName)) continue;
                    names.Add(cond.MeasurementName);
                }
            }
        }

        var result = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var name in names)
        {
            int n = 0;
            double mean = 0, m2 = 0;
            foreach (var entry in profile.ListedMeasurementCache().Select(kv => kv.Value))
            {
                if (entry == null) continue;
                if (!entry.Measurements.TryGetValue(name, out var v) || !v.HasValue) continue;
                n++;
                double delta = v.Value - mean;
                mean += delta / n;
                double delta2 = v.Value - mean;
                m2 += delta * delta2;
            }
            result[name] = n >= 2 ? Math.Sqrt(m2 / (n - 1)) : 0.0;
        }
        return result;
    }

    /// <summary>Expands <paramref name="rules"/> to every rule reachable through DescriptorRef
    /// conditions — the set the scorer can tunnel into. A ref to a Category's <i>default</i> value
    /// pulls in that whole Category, since the default's synthesized margin is built from every
    /// rival rule there (<see cref="ScoreCategoryDefault"/>). Ignores gender/draft eligibility;
    /// callers filter if they need to.</summary>
    private static List<VM_MeasurementRule> ExpandDescriptorRefClosure(
        VM_BodyTypeProfile profile, IEnumerable<VM_MeasurementRule> rules,
        IReadOnlyDictionary<string, string> defaultsByCategory)
    {
        var closure = new List<VM_MeasurementRule>();
        var seen = new HashSet<VM_MeasurementRule>();
        foreach (var r in rules)
        {
            if (r != null && seen.Add(r)) closure.Add(r);
        }
        for (int i = 0; i < closure.Count; i++)
        {
            foreach (var group in closure[i].Groups)
            {
                if (group?.Conditions == null) continue;
                foreach (var cond in group.Conditions)
                {
                    if (cond == null || cond.Kind != MeasurementConditionKind.DescriptorRef) continue;
                    if (string.IsNullOrEmpty(cond.RefCategory) || string.IsNullOrEmpty(cond.RefValue)) continue;
                    // A ref to the referenced Category's *default* value tunnels into the
                    // synthesized default margin, which is built from every rival rule in
                    // that Category (ScoreCategoryDefault) — so the whole Category joins the
                    // closure, not just the rules that produce the referenced value.
                    bool refIsDefault = IsCategoryDefault(cond.RefCategory, cond.RefValue, defaultsByCategory);
                    foreach (var producer in profile.Rules)
                    {
                        if (producer == null) continue;
                        if (!string.Equals(producer.DescriptorCategory, cond.RefCategory, StringComparison.Ordinal))
                            continue;
                        if (!refIsDefault
                            && !string.Equals(producer.DescriptorValue, cond.RefValue, StringComparison.Ordinal))
                            continue;
                        if (seen.Add(producer)) closure.Add(producer);
                    }
                }
            }
        }

        return closure;
    }

    /// <summary>True for comparators that produce a continuous "value − threshold" margin
    /// (the four directional comparators). Equal/NotEqual are excluded because their margin
    /// is essentially binary (within ε or not) and would dominate the min-across-conditions
    /// reduction with values incomparable to the directional margins.</summary>
    private static bool IsContinuousComparator(MeasurementComparator cmp)
        => cmp == MeasurementComparator.LessThan
        || cmp == MeasurementComparator.LessThanOrEqual
        || cmp == MeasurementComparator.GreaterThan
        || cmp == MeasurementComparator.GreaterThanOrEqual;

    /// <summary>Computes a single rule's match-strength score against a row's cached
    /// measurements. Score = max over OR-groups of (min over scorable conditions in that
    /// group of normalized margin) — soft-logic composition (max = OR, min = AND, sign flip
    /// = NOT) so the score stays in the chosen unit (σ or fraction-of-threshold) at every
    /// nesting level.
    /// <para>DescriptorRef conditions are scored by <b>tunneling</b>: the referenced
    /// (Category, Value)'s own rules — the gender-eligible producers in
    /// <paramref name="allRules"/> — are scored recursively and their best result becomes
    /// this condition's margin (negated refs flip the sign, so "must NOT be X" is satisfied
    /// exactly as strongly as X fails). This is what lets aggregator rules like
    /// Build:Powerful (pure DescriptorRef groups) produce real margins instead of the flat
    /// 0.0 they scored before. The referenced value is scored via
    /// <see cref="ScoreDescriptorValue"/>, so a ref to a Category's <b>default</b> value
    /// (e.g. [Belly:Normal]) tunnels into the synthesized default margin
    /// (<see cref="ScoreCategoryDefault"/>) even when that value has no live rule of its
    /// own. A ref to a value that is unreachable — neither a gender-eligible producer nor a
    /// default with at least one rival — keeps the old binary treatment: it contributes
    /// nothing to the min and the scan's verdict is trusted. A reachable value that can't be
    /// scored (stale cache, cycle) makes the group un-scorable, mirroring the
    /// missing-measurement path.</para>
    /// <para>Groups with no scorable condition at all (only Equal/NotEqual or unreachable
    /// refs) carry no margin information and drop out of the max — they used to score a
    /// flat 0.0, which is indistinguishable from "exactly on the boundary" and, once negated
    /// into a default margin, would read as "barely default" instead of "unknown". Disabled
    /// groups are skipped, matching <see cref="MeasurementMath.RuleMatches"/> — a muted
    /// branch must not feed the badge. Returns null when no group is scorable — a stale
    /// cache, an all-disabled rule (how the live profiles park a default value's legacy
    /// rule), or a rule made only of binary conditions.</para></summary>
    /// <param name="rule">Rule to evaluate. Must already have a matching descriptor; caller
    /// filters by descriptor before calling.</param>
    /// <param name="measurements">Row's cached values, keyed by measurement name. Float?
    /// because failed evaluations land in the cache as null.</param>
    /// <param name="mode">Normalization choice. <see cref="MarginScoreMode.Off"/> returns
    /// null — caller is expected to gate on Off itself, this is just defensive.</param>
    /// <param name="stdDevs">Population std-dev per measurement name. Required when mode is
    /// StdDevNormalized; ignored when PercentOfThreshold. Computed over the DescriptorRef
    /// closure (see <see cref="ComputePopulationStdDevs"/>) so tunneled conditions find
    /// their sigmas here too.</param>
    /// <param name="allRules">Every rule on the profile — the resolution set for
    /// DescriptorRef tunneling.</param>
    /// <param name="defaultsByCategory">The profile's per-Category default values
    /// (<see cref="VM_BodyTypeProfile.GetDefaultValuesByCategory"/>). Lets a ref to a
    /// default value tunnel into the synthesized default margin. Null disables that path
    /// (every default-valued ref then falls back to the producer-only rules).</param>
    /// <param name="rowGender">Gender of the row being scored. Referenced rules whose
    /// <see cref="VM_MeasurementRule.Gender"/> excludes it are not tunneled into (mirrors
    /// <see cref="BodySlideMeasurementEvaluator.RuleGenderMatches"/> at scan time).</param>
    /// <param name="ctx">Per-row scoring context (<see cref="RuleScoreContext"/>): the
    /// DescriptorRef recursion stack — a ref that loops back into a rule on it returns null
    /// instead of recursing (the editor blocks cycles, but hand-edited JSON can still author
    /// one) — plus a memo of finished rule scores, so shared sub-rules (Build's rivals all
    /// tunnel into the same Arms/Belly producers) are scored once per row. Null at a
    /// one-off call creates a private context; callers scoring several values of one row
    /// should share one.</param>
    private static double? ScoreRuleAgainstMeasurements(
        VM_MeasurementRule rule,
        IReadOnlyDictionary<string, float?> measurements,
        MarginScoreMode mode,
        Dictionary<string, double> stdDevs,
        IReadOnlyList<VM_MeasurementRule> allRules,
        IReadOnlyDictionary<string, string> defaultsByCategory,
        Gender rowGender,
        RuleScoreContext ctx = null)
    {
        if (mode == MarginScoreMode.Off) return null;
        if (rule == null || rule.Groups.Count == 0) return null;

        ctx ??= new RuleScoreContext();
        if (ctx.Memo.TryGetValue(rule, out var memoized)) return memoized;

        // Cycle guard: if this rule is already on the recursion stack, the DescriptorRef
        // chain loops — bail with "un-scorable" rather than recursing forever. Add/Remove
        // (rather than a copied set) keeps the guard allocation-free per condition; the
        // finally guarantees the stack unwinds even if a condition read throws. The hit is
        // counted so the rules above it know their result is stack-dependent (see the memo
        // write at the bottom).
        if (!ctx.Active.Add(rule)) { ctx.CycleHits++; return null; }
        int cycleHitsAtEntry = ctx.CycleHits;
        try
        {
        double? best = null;
        foreach (var group in rule.Groups)
        {
            if (group?.Conditions == null || group.Conditions.Count == 0) continue;
            // Muted OR-branch: the evaluator ignores it (MeasurementMath.RuleMatches), so
            // its margins must not raise the score either.
            if (group.IsDisabled) continue;

            double? groupMin = null;
            bool hasScoredCondition = false;
            bool groupValid = true;

            foreach (var cond in group.Conditions)
            {
                if (cond == null) { groupValid = false; break; }

                if (cond.Kind == MeasurementConditionKind.DescriptorRef)
                {
                    // Tunnel into the referenced descriptor value: its badge-equivalent
                    // score (best gender-eligible producer rule, or the synthesized
                    // Category-default margin when the value is its Category's default)
                    // becomes this condition's margin. Malformed refs (blank Category/Value)
                    // keep the old binary skip.
                    if (string.IsNullOrEmpty(cond.RefCategory) || string.IsNullOrEmpty(cond.RefValue))
                        continue;
                    // Unreachable value (no eligible producer, and not a default with a
                    // rival to measure against): binary as before — trust the scan.
                    if (!IsReachableDescriptorValue(cond.RefCategory, cond.RefValue, allRules, defaultsByCategory, rowGender))
                        continue;
                    double? refScore = ScoreDescriptorValue(
                        cond.RefCategory, cond.RefValue, measurements, mode, stdDevs,
                        allRules, defaultsByCategory, rowGender, ctx, out _);
                    if (!refScore.HasValue) { groupValid = false; break; }
                    double margin = cond.Negate ? -refScore.Value : refScore.Value;
                    if (!groupMin.HasValue || margin < groupMin.Value) groupMin = margin;
                    hasScoredCondition = true;
                    continue;
                }

                // Binary Equal/NotEqual conditions don't contribute a numeric margin. We
                // still trust the upstream scan's verdict on whether the group as a whole
                // matched — only continuous conditions feed the min.
                if (cond.Kind != MeasurementConditionKind.Measurement) continue;
                if (!IsContinuousComparator(cond.Comparator)) continue;
                if (string.IsNullOrEmpty(cond.MeasurementName)) continue;
                if (!measurements.TryGetValue(cond.MeasurementName, out var vBox) || !vBox.HasValue)
                {
                    // A continuous condition can't be evaluated → treat the group as
                    // un-scorable. Move on to the next group rather than feeding a
                    // sentinel into the min.
                    groupValid = false;
                    break;
                }

                double v = vBox.Value;
                double t = cond.Value;
                var cmp = cond.Comparator;
                double raw = (cmp == MeasurementComparator.LessThan || cmp == MeasurementComparator.LessThanOrEqual)
                    ? t - v
                    : v - t;

                double normalized;
                switch (mode)
                {
                    case MarginScoreMode.StdDevNormalized:
                    {
                        double sigma = 0.0;
                        stdDevs?.TryGetValue(cond.MeasurementName, out sigma);
                        // sigma ≤ 0 means every preset has the same value for this measurement
                        // (or n<2). Fall back to percent-of-threshold so the row still gets a
                        // meaningful score instead of dividing by zero.
                        if (sigma > 1e-9)
                            normalized = raw / sigma;
                        else if (Math.Abs(t) > 1e-6)
                            normalized = raw / Math.Abs(t);
                        else
                            normalized = raw;
                        break;
                    }
                    case MarginScoreMode.PercentOfThreshold:
                        normalized = Math.Abs(t) > 1e-6 ? raw / Math.Abs(t) : raw;
                        break;
                    default:
                        normalized = raw;
                        break;
                }

                if (!groupMin.HasValue || normalized < groupMin.Value) groupMin = normalized;
                hasScoredCondition = true;
            }

            if (!groupValid) continue;
            // No continuous or tunneled condition in this group → no margin information.
            // Drop it from the max rather than feeding a 0.0 sentinel that would read as
            // "exactly on the boundary" (and, negated into a default margin, as "barely
            // default"). The scan's verdict on whether the group *matched* is unaffected —
            // this only decides whether the badge gets a number.
            if (!hasScoredCondition) continue;
            double groupScore = groupMin!.Value;
            if (!best.HasValue || groupScore > best.Value) best = groupScore;
        }
        // Memoize only cycle-free results: a subtree that never tripped the guard was
        // evaluated exactly as it would be from an empty stack, so its score is a pure
        // function of the rule for this row. A cycle-truncated null is not — it depends on
        // which rules happened to be up-chain — and is recomputed on the next visit.
        if (ctx.CycleHits == cycleHitsAtEntry) ctx.Memo[rule] = best;
        return best;
        }
        finally
        {
            ctx.Active.Remove(rule);
        }
    }

    /// <summary>Per-row scratch state threaded through the recursive scorer. Everything a
    /// rule's score depends on besides the rule itself — measurements, mode, sigmas, gender,
    /// defaults — is fixed for one row, so within a row a rule's score is a pure function
    /// of the rule and can be memoized. One instance per row; never reuse across rows.</summary>
    private sealed class RuleScoreContext
    {
        /// <summary>Rules currently being scored up-chain — the DescriptorRef recursion
        /// stack the cycle guard checks.</summary>
        public readonly HashSet<VM_MeasurementRule> Active = new();

        /// <summary>Finished, cycle-free rule scores for this row (null = unscorable).</summary>
        public readonly Dictionary<VM_MeasurementRule, double?> Memo = new();

        /// <summary>How many times the cycle guard has fired. A rule compares the count
        /// before and after its own evaluation to decide whether its result may be memoized.</summary>
        public int CycleHits;
    }

    /// <summary>True when <paramref name="value"/> is the configured default for
    /// <paramref name="category"/> in <paramref name="defaultsByCategory"/>. Null-safe on
    /// every argument so the scorer can be called without a defaults map (tests, or a
    /// caller that wants producer-only tunneling).</summary>
    private static bool IsCategoryDefault(
        string category, string value, IReadOnlyDictionary<string, string> defaultsByCategory)
    {
        if (defaultsByCategory == null || string.IsNullOrEmpty(category) || string.IsNullOrEmpty(value)) return false;
        return defaultsByCategory.TryGetValue(category, out var d)
               && string.Equals(d, value, StringComparison.Ordinal);
    }

    /// <summary>Whether a (Category, Value) can produce a margin at all for a row of
    /// <paramref name="rowGender"/>: it has at least one gender-eligible rule of its own, or
    /// it is its Category's default and the Category has at least one gender-eligible rival
    /// rule to measure the default against. A default in a rule-less Category is <i>not</i>
    /// reachable — it always fires, carries no information, and a ref to it should stay
    /// binary rather than making its group un-scorable.</summary>
    private static bool IsReachableDescriptorValue(
        string category, string value,
        IReadOnlyList<VM_MeasurementRule> allRules,
        IReadOnlyDictionary<string, string> defaultsByCategory,
        Gender rowGender)
    {
        if (allRules == null || string.IsNullOrEmpty(category) || string.IsNullOrEmpty(value)) return false;
        bool isDefault = IsCategoryDefault(category, value, defaultsByCategory);
        foreach (var rule in allRules)
        {
            if (rule == null) continue;
            if (!string.Equals(rule.DescriptorCategory, category, StringComparison.Ordinal)) continue;
            if (!BodySlideMeasurementEvaluator.RuleGenderMatches(rule.Gender, rowGender)) continue;
            // An own-value rule is a producer; for the default, any other rule in the
            // Category is a rival the default margin can be measured against.
            if (isDefault || string.Equals(rule.DescriptorValue, value, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    /// <summary>Scores a (Category, Value) the way the Match Presets badge does — the single
    /// entry point the row loop, the sibling tooltip and DescriptorRef tunneling all share,
    /// so a value scores identically wherever it is looked at.
    /// <para>Score = max of (a) the best margin across the value's gender-eligible rules
    /// (<see cref="ScoreRuleAgainstMeasurements"/>) and (b), when the value is its Category's
    /// configured default, the synthesized default margin
    /// (<see cref="ScoreCategoryDefault"/>). The max is the soft-OR of the two ways a row
    /// can hold the value: its own rule fires, or every rival fails and the default steps
    /// in. The sign is therefore right in every combination — negative exactly when the own
    /// rules fail <i>and</i> some rival matches, i.e. when the row does not carry the value.
    /// A default value whose legacy rule is fully disabled (how the live profiles park it)
    /// scores purely via (b).</para></summary>
    /// <param name="viaDefault">True when the returned number is the default margin (b)
    /// rather than an own-rule margin (a). Callers label the number differently: a rule's
    /// score is depth inside its own region, the default's is distance from the nearest
    /// rival. Same units and decision surface, so ranking across the two stays valid.</param>
    /// <returns>Null when nothing is scorable — no eligible rule and no scorable rival.</returns>
    private static double? ScoreDescriptorValue(
        string category,
        string value,
        IReadOnlyDictionary<string, float?> measurements,
        MarginScoreMode mode,
        Dictionary<string, double> stdDevs,
        IReadOnlyList<VM_MeasurementRule> allRules,
        IReadOnlyDictionary<string, string> defaultsByCategory,
        Gender rowGender,
        RuleScoreContext ctx,
        out bool viaDefault)
    {
        viaDefault = false;
        if (mode == MarginScoreMode.Off) return null;
        if (allRules == null || string.IsNullOrEmpty(category) || string.IsNullOrEmpty(value)) return null;

        double? best = null;
        foreach (var rule in allRules)
        {
            if (rule == null) continue;
            if (!string.Equals(rule.DescriptorCategory, category, StringComparison.Ordinal)
                || !string.Equals(rule.DescriptorValue, value, StringComparison.Ordinal))
                continue;
            // Gender-scoped rules only score rows they'd fire for at scan time (mirrors
            // BodySlideMeasurementEvaluator.FilterEligibleRules) — otherwise a Male-only
            // variant's margins would leak into Female rows through the max.
            if (!BodySlideMeasurementEvaluator.RuleGenderMatches(rule.Gender, rowGender)) continue;
            double? s = ScoreRuleAgainstMeasurements(
                rule, measurements, mode, stdDevs, allRules, defaultsByCategory, rowGender, ctx);
            if (s.HasValue && (!best.HasValue || s.Value > best.Value)) best = s;
        }

        if (IsCategoryDefault(category, value, defaultsByCategory))
        {
            double? d = ScoreCategoryDefault(
                category, value, measurements, mode, stdDevs, allRules, defaultsByCategory, rowGender, ctx);
            if (d.HasValue && (!best.HasValue || d.Value > best.Value))
            {
                best = d;
                viaDefault = true;
            }
        }
        return best;
    }

    /// <summary>Margin for a Category-<b>default</b> assignment — the pseudo-rule "no other
    /// rule in this Category fires". The scan emits the default exactly when no sibling rule
    /// matches (<see cref="BodySlideMeasurementEvaluator.ComputeDefaultDescriptors"/>), and
    /// a rule matches exactly when its score is positive, so
    /// <c>score(default) = −max over gender-eligible rival rules of score(rule)</c>.
    /// Positive exactly when the default fires; the magnitude is how far (in the mode's
    /// unit) the row would have to move to escape the default through its nearest rival.
    /// <para>No CNF blow-up: negating an OR-of-ANDs only distributes in boolean logic. The
    /// scorer's aggregation is already a lattice (max = OR, min = AND), where De Morgan on
    /// the outer max collapses to one sign flip. Cost is O(rivals), each scored with the
    /// full tunneling machinery — so a pure-DescriptorRef Category like Build gets a real
    /// number for its default: the distance to the nearest measurement change that flips a
    /// descriptor that flips Build.</para>
    /// <para>Own-value rules (a legacy rule for the default value itself) are not rivals —
    /// matching one keeps the value rather than escaping it — so they are excluded here and
    /// folded in by <see cref="ScoreDescriptorValue"/> instead. A rival that can't be scored
    /// (stale cache, all-disabled, binary-only, cycle) drops out of the max instead of
    /// contributing a sentinel; when <i>no</i> rival is scorable the result is null
    /// (unscored), not +∞.</para></summary>
    private static double? ScoreCategoryDefault(
        string category,
        string defaultValue,
        IReadOnlyDictionary<string, float?> measurements,
        MarginScoreMode mode,
        Dictionary<string, double> stdDevs,
        IReadOnlyList<VM_MeasurementRule> allRules,
        IReadOnlyDictionary<string, string> defaultsByCategory,
        Gender rowGender,
        RuleScoreContext ctx = null)
    {
        if (mode == MarginScoreMode.Off) return null;
        if (allRules == null || string.IsNullOrEmpty(category) || string.IsNullOrEmpty(defaultValue)) return null;

        double? nearestRival = null;
        foreach (var rule in allRules)
        {
            if (rule == null) continue;
            if (!string.Equals(rule.DescriptorCategory, category, StringComparison.Ordinal)) continue;
            if (string.Equals(rule.DescriptorValue, defaultValue, StringComparison.Ordinal)) continue;
            if (!BodySlideMeasurementEvaluator.RuleGenderMatches(rule.Gender, rowGender)) continue;
            double? s = ScoreRuleAgainstMeasurements(
                rule, measurements, mode, stdDevs, allRules, defaultsByCategory, rowGender, ctx);
            if (s.HasValue && (!nearestRival.HasValue || s.Value > nearestRival.Value)) nearestRival = s;
        }
        return nearestRival.HasValue ? -nearestRival.Value : null;
    }

    // ─────────────────────────────────────────────────────────────────────────────
    //  "Closest assignment" readouts. Both the Rules tab's inline "Next closest match"
    //  and the Match Presets row tooltip answer the same question for one (row,
    //  Category): given the value the scan assigned, which *other* value in the Category
    //  comes closest to taking it, and by how much? The gap is the assigned value's
    //  margin minus the rival's, in the same unit the badge uses — so "0.73σ" reads as
    //  "the row would have to move 0.73 standard deviations before that rival wins".
    // ─────────────────────────────────────────────────────────────────────────────

    /// <summary>Unit the closest-assignment readouts report in. Follows the Match Presets
    /// sort mode when that mode is itself a margin metric (so the tooltip's numbers and the
    /// blue badge agree), and falls back to std-dev normalization everywhere else — the
    /// Rules tab has no sort selector at all, and the MeasurementValue / Off modes carry no
    /// margin unit of their own. Never returns <see cref="MarginScoreMode.Off"/>, so callers
    /// always get a scorable metric.</summary>
    internal static MarginScoreMode ResolveClosestAssignmentMetric(MarginScoreMode sortMode)
        => sortMode == MarginScoreMode.PercentOfThreshold
           || sortMode == MarginScoreMode.SimilarityToPercentOfThreshold
            ? MarginScoreMode.PercentOfThreshold
            : MarginScoreMode.StdDevNormalized;

    /// <summary>Public entry point for population sigmas over <i>every</i> rule on the
    /// profile. The closest-assignment readouts score values across all Categories (the
    /// tooltip) or a Category the caller doesn't pre-filter (the Rules tab), so the sigma
    /// table has to cover every measurement any rule can reach rather than one descriptor's
    /// closure. Computed once per list refresh — it's O(names × cache entries).</summary>
    internal static Dictionary<string, double> ComputeStdDevsForAllRules(VM_BodyTypeProfile profile)
        => profile == null
            ? new Dictionary<string, double>(StringComparer.Ordinal)
            : ComputePopulationStdDevs(
                profile, profile.Rules.ToList(), profile.GetDefaultValuesByCategory());

    /// <summary>Names of every measurement that can decide <paramref name="category"/> for a
    /// <paramref name="gender"/> slice: those in the Category's own gender-eligible rules plus
    /// every rule reachable from them through DescriptorRef conditions. Unlike the sigma table,
    /// Equal/NotEqual conditions count too — they still gate the Category. Ordered as the
    /// profile's Measurements list, so the Show Spread metric picker reads like the Measurements tab.</summary>
    internal static List<string> CollectCategoryMeasurementNames(
        VM_BodyTypeProfile profile, string category, Gender gender)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (profile == null || string.IsNullOrEmpty(category)) return new List<string>();

        var own = profile.Rules.Where(r => r != null
            && string.Equals(r.DescriptorCategory, category, StringComparison.Ordinal)
            && BodySlideMeasurementEvaluator.RuleGenderMatches(r.Gender, gender));
        foreach (var rule in ExpandDescriptorRefClosure(profile, own, profile.GetDefaultValuesByCategory()))
        {
            if (!BodySlideMeasurementEvaluator.RuleGenderMatches(rule.Gender, gender)) continue;
            foreach (var group in rule.Groups)
            {
                if (group?.Conditions == null || group.IsDisabled) continue;
                foreach (var cond in group.Conditions)
                {
                    if (cond?.Kind != MeasurementConditionKind.Measurement) continue;
                    if (!string.IsNullOrEmpty(cond.MeasurementName)) names.Add(cond.MeasurementName);
                }
            }
        }

        var ordered = new List<string>();
        foreach (var def in profile.Measurements)
        {
            if (def?.Name != null && names.Remove(def.Name)) ordered.Add(def.Name);
        }
        // Names a rule references that no longer have a definition still get a column, last.
        ordered.AddRange(names.OrderBy(n => n, StringComparer.Ordinal));
        return ordered;
    }

    /// <summary>σ-normalized margin score of one slice for (<paramref name="category"/>,
    /// <paramref name="value"/>) — the same number the Match Presets "score" badge shows with
    /// StdDevNormalized sorting. Positive when the slice carries the value, magnitude = distance
    /// from the rule boundary. Null when nothing is scorable. <paramref name="stdDevs"/> should come
    /// from <see cref="ComputeStdDevsForAllRules"/>, computed once per batch of slices.</summary>
    internal static double? ScoreSliceForValue(
        string category,
        string value,
        IReadOnlyDictionary<string, float?> measurements,
        Dictionary<string, double> stdDevs,
        IReadOnlyList<VM_MeasurementRule> allRules,
        IReadOnlyDictionary<string, string> defaultsByCategory,
        Gender gender)
    {
        if (measurements == null) return null;
        return ScoreDescriptorValue(
            category, value, measurements, MarginScoreMode.StdDevNormalized, stdDevs,
            allRules, defaultsByCategory, gender, new RuleScoreContext(), out _);
    }

    /// <summary>Every value in <paramref name="category"/> that could carry a margin for a
    /// row of <paramref name="rowGender"/>: each value with at least one gender-eligible
    /// rule, plus the Category's configured default (scorable through the synthesized
    /// default margin even with no rule of its own). Ordinal dedupe, insertion order —
    /// callers rank or sort as they need.</summary>
    private static List<string> CollectCategoryValues(
        string category,
        IReadOnlyList<VM_MeasurementRule> allRules,
        IReadOnlyDictionary<string, string> defaultsByCategory,
        Gender rowGender)
    {
        var values = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (allRules != null)
        {
            foreach (var rule in allRules)
            {
                if (rule == null) continue;
                if (!string.Equals(rule.DescriptorCategory, category, StringComparison.Ordinal)) continue;
                if (!BodySlideMeasurementEvaluator.RuleGenderMatches(rule.Gender, rowGender)) continue;
                var v = rule.DescriptorValue ?? "";
                if (v.Length == 0) continue;
                if (seen.Add(v)) values.Add(v);
            }
        }
        if (defaultsByCategory != null
            && defaultsByCategory.TryGetValue(category, out var categoryDefault)
            && !string.IsNullOrEmpty(categoryDefault)
            && seen.Add(categoryDefault))
        {
            values.Add(categoryDefault);
        }
        return values;
    }

    /// <summary>Highest-scoring value in <paramref name="category"/> other than
    /// <paramref name="assignedValue"/>, with the margin gap separating the two.
    /// <para><paramref name="gap"/> is <c>score(assigned) − score(rival)</c>. It is normally
    /// positive (the scan assigned the value that scores highest), but it can come out
    /// negative when the two disagree — a rule that fired on a descriptor seed the scorer
    /// can't project, say — and the sign is reported honestly rather than clamped, since a
    /// negative gap is exactly the "this row's label looks wrong" signal the readout exists
    /// to surface. Null when the assigned value itself is unscorable; the rival name is still
    /// returned in that case so the user sees *what* is close even when "how close" is
    /// unknowable.</para></summary>
    /// <param name="ctx">Row-scoped memo, shared across every Category on the same row so a
    /// rule reachable from several Categories is scored once. Null creates a private one.</param>
    /// <returns>False when the Category has no scorable rival at all (a single-value
    /// Category, or every rival unscorable against this row's cached measurements).</returns>
    private static bool TryGetClosestRival(
        string category,
        string assignedValue,
        IReadOnlyDictionary<string, float?> measurements,
        MarginScoreMode mode,
        Dictionary<string, double> stdDevs,
        IReadOnlyList<VM_MeasurementRule> allRules,
        IReadOnlyDictionary<string, string> defaultsByCategory,
        Gender rowGender,
        RuleScoreContext ctx,
        out string closestValue,
        out double? gap)
    {
        closestValue = "";
        gap = null;
        if (string.IsNullOrEmpty(category) || string.IsNullOrEmpty(assignedValue)) return false;
        ctx ??= new RuleScoreContext();

        double? bestRival = null;
        foreach (var v in CollectCategoryValues(category, allRules, defaultsByCategory, rowGender))
        {
            if (string.Equals(v, assignedValue, StringComparison.Ordinal)) continue;
            double? s = ScoreDescriptorValue(
                category, v, measurements, mode, stdDevs, allRules, defaultsByCategory, rowGender, ctx,
                out _);
            if (!s.HasValue) continue;
            if (!bestRival.HasValue || s.Value > bestRival.Value)
            {
                bestRival = s;
                closestValue = v;
            }
        }
        if (!bestRival.HasValue) return false;

        double? assigned = ScoreDescriptorValue(
            category, assignedValue, measurements, mode, stdDevs, allRules, defaultsByCategory, rowGender, ctx,
            out _);
        if (assigned.HasValue) gap = assigned.Value - bestRival.Value;
        return true;
    }

    /// <summary>Formats a closest-rival pair as <c>"Rectangle (0.73σ)"</c> — the shared
    /// rendering for the Rules-tab suffix and the tooltip's indented rival line. An
    /// unscorable gap renders as an em dash rather than being dropped, so the rival's
    /// identity still reaches the user. Returns empty string when there is no rival.</summary>
    private static string FormatClosestRival(
        string category,
        string assignedValue,
        IReadOnlyDictionary<string, float?> measurements,
        MarginScoreMode mode,
        Dictionary<string, double> stdDevs,
        IReadOnlyList<VM_MeasurementRule> allRules,
        IReadOnlyDictionary<string, string> defaultsByCategory,
        Gender rowGender,
        RuleScoreContext ctx)
    {
        if (!TryGetClosestRival(
                category, assignedValue, measurements, mode, stdDevs, allRules, defaultsByCategory,
                rowGender, ctx, out string rival, out double? gap))
            return "";
        return rival + " (" + (gap.HasValue ? FormatGapNumber(gap.Value, mode) : "—") + ")";
    }

    /// <summary>Formats a margin <i>distance</i> (the closest-assignment gap) in the unit of
    /// <paramref name="mode"/>. Unlike <see cref="FormatScoreNumber"/> there is no "+" on
    /// positives: a gap is read as a separation, and the expected case is positive, so a
    /// sign is only worth the ink when it's negative (the rival out-scores the value the row
    /// actually holds).</summary>
    private static string FormatGapNumber(double gap, MarginScoreMode mode)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        return mode == MarginScoreMode.PercentOfThreshold
            ? (gap * 100.0).ToString("F0", inv) + "%"
            : gap.ToString("F2", inv) + "σ";
    }

    /// <summary>Builds the Match Presets row tooltip: the slice's identity, then one block
    /// per descriptor Category the scan assigned — Category, the assigned value and its
    /// margin score, and (when <paramref name="includeClosest"/>) the runner-up value with
    /// the gap to it. Categories are listed alphabetically so the same axis sits in the same
    /// place on every row the user hovers.
    /// <para>This is the whole per-row readout: the list itself shows only name / weight /
    /// gender, so everything the old inline <c>Category:Value, Category:Value…</c> line
    /// carried lives here, one Category per line instead of one long wrap.</para>
    /// <para>A Category the scan assigned more than one value gets an <c>(N assigned)</c>
    /// marker on each of its lines. Nothing forbids two rules in one Category both firing,
    /// but it usually means their conditions overlap — and the pair reads as a duplicated
    /// line without the marker, since each line names the same Category.</para>
    /// <para>One <see cref="RuleScoreContext"/> spans every Category on the row, so a rule
    /// several Categories tunnel into (the Arms/Belly producers behind Build, say) is scored
    /// once per row however many times it is asked for.</para></summary>
    private static string BuildRowDescriptorTooltip(
        VM_PresetScanRow row,
        VM_BodyTypeProfile profile,
        bool includeClosest,
        MarginScoreMode mode,
        Func<Dictionary<string, double>> stdDevsFactory,
        IReadOnlyList<VM_MeasurementRule> allRules,
        IReadOnlyDictionary<string, string> defaultsByCategory)
    {
        if (row == null) return "";

        var sb = new System.Text.StringBuilder();
        sb.Append(row.Display);

        var assignments = row.Matches
            .Where(d => d != null && !string.IsNullOrEmpty(d.Category))
            .Select(d => (Category: d.Category, Value: d.Value ?? ""))
            .OrderBy(d => d.Category, StringComparer.OrdinalIgnoreCase)
            .ThenBy(d => d.Value, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (assignments.Count == 0)
        {
            sb.Append("\n\n(no descriptors assigned)");
            return sb.ToString();
        }

        // Categories the scan assigned more than one value — two rules in the same Category
        // both fired. Legal (nothing stops it) but almost always a rule-overlap the author
        // wants to know about, and without the marker the extra line just reads as a
        // duplicate. Counted up front so every line of such a Category carries the marker,
        // not only the first.
        var perCategoryCount = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var a in assignments)
            perCategoryCount[a.Category] = perCategoryCount.TryGetValue(a.Category, out int n) ? n + 1 : 1;

        // No cached measurements means no margins — list the assignments bare rather than
        // suppressing the tooltip, since the assignment set is the primary content and the
        // scores are the annotation.
        profile.MeasurementCache.TryGetValue((row.PresetLabel, row.Gender, row.Weight), out var entry);
        var measurements = entry?.Measurements;

        // Sigmas are only pulled when a line actually needs a number, so a row with no
        // cached measurements never triggers the population pass.
        Dictionary<string, double> stdDevs = null;
        bool stdDevsResolved = false;
        Dictionary<string, double> Sigmas()
        {
            if (!stdDevsResolved) { stdDevs = stdDevsFactory?.Invoke(); stdDevsResolved = true; }
            return stdDevs;
        }

        var ctx = new RuleScoreContext();
        sb.Append('\n');
        foreach (var a in assignments)
        {
            sb.Append('\n').Append(a.Category);
            if (perCategoryCount.TryGetValue(a.Category, out int assignedCount) && assignedCount > 1)
                sb.Append(" (").Append(assignedCount).Append(" assigned)");
            sb.Append(": ").Append(a.Value);
            if (measurements == null) continue;

            double? score = ScoreDescriptorValue(
                a.Category, a.Value, measurements, mode, Sigmas(), allRules, defaultsByCategory,
                row.Gender, ctx, out bool viaDefault);
            if (score.HasValue)
            {
                sb.Append("  (").Append(FormatScoreNumber(score, mode));
                // Same distinction the badge draws: the default's number is distance from
                // the nearest rival, not depth inside a region of its own.
                if (viaDefault) sb.Append(", default");
                sb.Append(')');
            }

            if (!includeClosest) continue;
            string rival = FormatClosestRival(
                a.Category, a.Value, measurements, mode, Sigmas(), allRules, defaultsByCategory,
                row.Gender, ctx);
            // Stays on the Category's own line: one line per Category reads as a table, while
            // an indented continuation line doubled the block's height and broke that scan.
            if (rival.Length > 0) sb.Append("   next closest: ").Append(rival);
        }
        return sb.ToString();
    }

    /// <summary>Builds the Match Presets row's inline runner-up readout — <c>"Next closest:
    /// Rectangle (0.73σ)"</c> — for the descriptor value the row actually carries in the
    /// filtered Category: how much margin it would have to give up before the best-scoring
    /// rival in that Category took the label off it.
    /// <para><paramref name="scoredValue"/> is the filter's value, not necessarily the one the
    /// score badge reports — under a Similarity sort the badge scores the "vs:" target
    /// instead. The two are different questions and the caller resolves each separately; what
    /// they share is the unit.</para>
    /// <para>That unit follows the sort mode via <see cref="ResolveClosestAssignmentMetric"/> —
    /// percent-of-threshold when a %-normalized sort is active, standard deviations otherwise
    /// (including the Off and Measurement sorts, which carry no margin unit of their own).
    /// That is the same resolution the hover tooltip uses, so a row's inline gap and its
    /// tooltip gap for the same Category always read in the same unit.</para>
    /// <para>Empty string when the row has no cached measurements or the Category has no
    /// scorable rival, so the row simply renders with the badge alone.</para></summary>
    private static string BuildRowClosestAssignment(
        VM_PresetScanRow row,
        VM_BodyTypeProfile profile,
        string category,
        string scoredValue,
        MarginScoreMode mode,
        Func<Dictionary<string, double>> stdDevsFactory,
        IReadOnlyList<VM_MeasurementRule> allRules,
        IReadOnlyDictionary<string, string> defaultsByCategory)
    {
        if (row == null || profile == null) return "";
        if (!profile.MeasurementCache.TryGetValue(
                (row.PresetLabel, row.Gender, row.Weight), out var entry)
            || entry?.Measurements == null)
            return "";

        string rival = FormatClosestRival(
            category, scoredValue, entry.Measurements, mode, stdDevsFactory?.Invoke(),
            allRules, defaultsByCategory, row.Gender, ctx: null);
        return rival.Length > 0 ? "Next closest: " + rival : "";
    }

    /// <summary>Formats the Rules-tab inline suffix — <c>"Next closest match: Rectangle
    /// (0.73σ)"</c> — for one (slice, Category, assigned value). Empty string when the
    /// Category has no scorable rival or the slice has no cached measurements, so the row
    /// simply renders without the suffix.
    /// <para>Exposed to <see cref="VM_BodyTypeProfile"/> (which owns the Rules-tab list) as
    /// the single entry point into the scorer, so both tabs' readouts can't drift.</para></summary>
    internal static string BuildClosestAssignmentSuffix(
        VM_BodyTypeProfile profile,
        string category,
        string assignedValue,
        (string PresetLabel, Gender Gender, int Weight) slice,
        Dictionary<string, double> stdDevs,
        IReadOnlyList<VM_MeasurementRule> allRules,
        IReadOnlyDictionary<string, string> defaultsByCategory)
    {
        if (profile == null || string.IsNullOrEmpty(category) || string.IsNullOrEmpty(assignedValue)) return "";
        if (!profile.MeasurementCache.TryGetValue(slice, out var entry) || entry?.Measurements == null) return "";

        string rival = FormatClosestRival(
            category, assignedValue, entry.Measurements, MarginScoreMode.StdDevNormalized, stdDevs,
            allRules, defaultsByCategory, slice.Gender, ctx: null);
        return rival.Length > 0 ? "Next closest match: " + rival : "";
    }

    /// <summary>Pre-formats <paramref name="score"/> for the row's <c>ScoreDisplay</c>
    /// property — i.e., the badge next to the preset name. Wraps <see cref="FormatScoreNumber"/>
    /// with a per-mode label prefix ("score" for the rule-margin modes, "value" for the
    /// MeasurementValue mode) so the badge reads as a complete sentence, and a
    /// <c>(default)</c> suffix when <paramref name="viaDefault"/> says the number is the
    /// synthesized Category-default margin (distance from the nearest rival) rather than an
    /// own-rule margin (depth inside the rule's region). Returns empty string when score is
    /// null so the binding renders no extra line.</summary>
    private static string FormatScore(double? score, MarginScoreMode mode, bool viaDefault = false)
    {
        var bare = FormatScoreNumber(score, mode);
        if (bare.Length == 0) return "";
        string labelled = mode == MarginScoreMode.MeasurementValue ? "value " + bare : "score " + bare;
        return viaDefault ? labelled + " (default)" : labelled;
    }

    /// <summary>Pre-formats just the numeric portion of a score (e.g. <c>"+0.03σ"</c>,
    /// <c>"-45%"</c>, <c>"1.234"</c>) for contexts that already supply their own label — most
    /// importantly the sibling-scores tooltip, where each line has the descriptor name as the
    /// label and only needs the value. Empty string for null scores; unit suffix differs by
    /// mode. The rule-margin modes get a signed prefix (clearance past the threshold is the
    /// meaningful signal); MeasurementValue is reported as a plain F3 value (sign is part of
    /// the number itself, not a margin-direction indicator).</summary>
    private static string FormatScoreNumber(double? score, MarginScoreMode mode)
    {
        if (!score.HasValue) return "";
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        switch (mode)
        {
            case MarginScoreMode.StdDevNormalized:
            {
                string sign = score.Value >= 0 ? "+" : "";
                return sign + score.Value.ToString("F2", inv) + "σ";
            }
            case MarginScoreMode.PercentOfThreshold:
            {
                string sign = score.Value >= 0 ? "+" : "";
                return sign + (score.Value * 100.0).ToString("F0", inv) + "%";
            }
            case MarginScoreMode.MeasurementValue:
                return score.Value.ToString("F3", inv);
            default:
                return "";
        }
    }

    /// <summary>Rebuilds <see cref="WeightFilterOptions"/> from the distinct weights present
    /// in the current profile's scan cache. Preserves existing <see cref="VM_WeightFilterOption.IsSelected"/>
    /// values where possible so a re-scan doesn't clobber the user's weight filter.</summary>
    private void RebuildWeightFilterOptions()
    {
        var profile = SelectedProfile;
        var priorSelections = WeightFilterOptions.ToDictionary(o => o.Weight, o => o.IsSelected);

        // Detach old subscriptions
        foreach (var o in WeightFilterOptions) o.PropertyChanged -= OnWeightFilterOptionChanged;
        WeightFilterOptions.Clear();

        if (profile == null) return;
        var weights = profile.ScanResults.Keys.Select(k => k.Weight).Distinct().OrderBy(w => w);
        foreach (var w in weights)
        {
            bool selected = priorSelections.TryGetValue(w, out var wasSelected) ? wasSelected : true;
            var opt = new VM_WeightFilterOption { Weight = w, IsSelected = selected };
            opt.PropertyChanged += OnWeightFilterOptionChanged;
            WeightFilterOptions.Add(opt);
        }
    }

    private void OnWeightFilterOptionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(VM_WeightFilterOption.IsSelected))
            RefreshMatchingPresets();
    }

    /// <summary>Bound to the Match Presets "All" weight-filter button.</summary>
    public RelayCommand SelectAllWeightsCommand => new(
        canExecute: _ => WeightFilterOptions.Any(o => !o.IsSelected),
        execute: _ => { foreach (var o in WeightFilterOptions) o.IsSelected = true; });

    /// <summary>Bound to the Match Presets "None" weight-filter button.</summary>
    public RelayCommand SelectNoWeightsCommand => new(
        canExecute: _ => WeightFilterOptions.Any(o => o.IsSelected),
        execute: _ => { foreach (var o in WeightFilterOptions) o.IsSelected = false; });

    private static bool DescriptorFilterAccepts(
        IReadOnlyList<BodyShapeDescriptor.LabelSignature> matches,
        HashSet<(string Category, string Value)> selectionKeys,
        DescriptorMatchMode mode)
    {
        if (selectionKeys.Count == 0) return true;
        var matchSet = matches.Select(m => (m.Category, m.Value)).ToHashSet();
        if (mode == DescriptorMatchMode.All)
        {
            foreach (var s in selectionKeys) if (!matchSet.Contains(s)) return false;
            return true;
        }
        // Any
        foreach (var s in selectionKeys) if (matchSet.Contains(s)) return true;
        return false;
    }

    /// <summary>Called by <see cref="VM_BodyTypeProfile.MarkScanResultsStale"/>. If the stale
    /// profile is the one currently shown, flip the editor's stale flag so the XAML shows the
    /// "Re-scan" nudge. Also schedules a debounced auto-rebuild for the cheap case (rule
    /// edits only) — measurements stay valid, descriptors just need to be re-derived from
    /// the existing cache.</summary>
    internal void OnProfileScanStale(VM_BodyTypeProfile profile)
    {
        if (ReferenceEquals(profile, SelectedProfile))
        {
            ScanCacheStale = true;
            // A second stale-causing edit while already stale leaves ScanCacheStale true→true (no
            // hook), but the drifted measurement set may have grown — refresh the reason explicitly.
            RefreshScanStaleReason();
            // Flip the Rules-tab list to its "stale" empty state immediately so the user
            // doesn't keep clicking rows whose underlying data is no longer current. The
            // debounced auto-rebuild below will repopulate it on the next tick if the
            // cache itself is still valid (rule-only edit, no measurement invalidation).
            profile.RefreshSelectedNodeMatchingPresets();
        }
        ScheduleAutoRebuildScanResults(profile);
    }

    /// <summary>Log passthrough for <see cref="VM_BodyTypeProfile.RenameMeasurementInCache"/> so the
    /// rename-without-recompute is visible in the activity log alongside the other cache events.</summary>
    internal void LogMeasurementCacheRename(string oldName, string newName, int movedEntries)
    {
        _logger?.LogMessage(
            $"MeasurementCache: renamed '{oldName}' → '{newName}' across {movedEntries} cached "
            + $"entr{(movedEntries == 1 ? "y" : "ies")}; values reused, no recompute needed "
            + "(persists to disk on the next scan/cache save).");
    }

    /// <summary>Log passthrough for <see cref="VM_BodyTypeProfile.RenameMeasurementInRules"/>.</summary>
    internal void LogMeasurementRuleRename(string oldName, string newName, int conditions)
    {
        _logger?.LogMessage(
            $"Rules: repointed {conditions} condition{(conditions == 1 ? "" : "s")} from measurement "
            + $"'{oldName}' to '{newName}' after the rename.");
    }

    /// <summary>Debounce timer driving the auto-rebuild on rule edits. A burst of edits
    /// during, e.g., dragging a threshold slider, collapses to a single rebuild after the
    /// user pauses for the timer's interval. Single-instance: only the most recently
    /// invalidated profile is queued; an earlier pending profile is dropped if a new
    /// invalidation arrives before the timer fires (the dropped profile's
    /// <c>ScanResultsStale</c> stays <c>true</c>, so the "Re-scan" badge surfaces the
    /// missed rebuild next time the user selects that profile, and the user can either
    /// scan manually or edit a rule to re-queue the rebuild).</summary>
    private System.Windows.Threading.DispatcherTimer? _scanResultsAutoRebuildTimer;

    /// <summary>Profile whose scan results are currently pending an auto-rebuild. Read in
    /// the tick handler to identify which profile to rebuild; cleared when the rebuild
    /// runs (or is skipped by a guard).</summary>
    private VM_BodyTypeProfile? _pendingAutoRebuildProfile;

    /// <summary>Queues a debounced <see cref="VM_BodyTypeProfile.RebuildScanResultsFromCache"/>
    /// call for <paramref name="profile"/>. The debounce window collapses bursts of
    /// rule edits into a single rebuild. Guards skip the queue when:
    /// <list type="bullet">
    /// <item><description>A real scan is in progress — the scan handles the rebuild itself.</description></item>
    /// <item><description><see cref="VM_BodyTypeProfile.MeasurementCacheStale"/> is set —
    /// measurements need actual recomputation (KV or Measurement edit), not just
    /// re-derivation. The "Re-scan" badge stays up and the user clicks Scan manually.</description></item>
    /// <item><description>The measurement cache is empty — no entries to rebuild descriptors
    /// from. Manual scan handles populating from scratch.</description></item>
    /// </list></summary>
    private void ScheduleAutoRebuildScanResults(VM_BodyTypeProfile profile)
    {
        if (profile == null) return;
        if (IsScanning) return;
        if (profile.MeasurementCacheStale) return;
        if (profile.MeasurementCache.Count == 0) return;

        _pendingAutoRebuildProfile = profile;

        if (_scanResultsAutoRebuildTimer == null)
        {
            _scanResultsAutoRebuildTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(300),
            };
            _scanResultsAutoRebuildTimer.Tick += OnAutoRebuildScanResultsTick;
        }
        _scanResultsAutoRebuildTimer.Stop();
        _scanResultsAutoRebuildTimer.Start();
    }

    /// <summary>Debounce-timer tick handler. Re-checks the guards (state may have changed
    /// during the debounce window — e.g., the user opened a measurement edit before the
    /// timer fired), rebuilds the profile's scan results from its measurement cache against
    /// its current rule set, and refreshes the editor's UI state if the rebuilt profile is
    /// the currently-selected one. Failures are logged but never propagate — a buggy rule
    /// shouldn't take down the editor; the manual Scan button is always available as a
    /// fallback.</summary>
    private void OnAutoRebuildScanResultsTick(object? sender, EventArgs e)
    {
        _scanResultsAutoRebuildTimer?.Stop();
        var profile = _pendingAutoRebuildProfile;
        _pendingAutoRebuildProfile = null;
        if (profile == null) return;

        // Re-check guards: state may have shifted during the debounce window.
        if (IsScanning) return;
        if (profile.MeasurementCacheStale) return;
        if (profile.MeasurementCache.Count == 0) return;

        try
        {
            var profileModel = profile.DumpToModel();
            profile.RebuildScanResultsFromCache(profileModel, includeDrafts: true);
            // RebuildScanResultsFromCache clears profile.ScanResultsStale (commit 0e988e33).
            if (ReferenceEquals(profile, SelectedProfile))
            {
                ScanCacheStale = false;
                int withMatches = profile.ScanResults.Count(kv => kv.Value.Count > 0);
                int empty = profile.ScanResults.Count - withMatches;
                ScanStatus = $"Auto-rebuilt: {profile.ScanResults.Count} slice(s) re-derived "
                             + $"from cache. {withMatches} with matches, {empty} empty.";
                RefreshMatchingPresets();
                // Auto-rebuild after a rule edit also changes the membership of the
                // Rules-tab matching-presets list (rule thresholds shifted, etc.). Refresh
                // it here so the Rules tab stays in lock-step with the Match Presets tab.
                profile.RefreshSelectedNodeMatchingPresets();
            }
        }
        catch (Exception ex)
        {
            _logger?.LogError("BodyTypeProfile auto-rebuild failed: " + ExceptionLogger.GetExceptionStack(ex));
        }
    }

    /// <summary>Loads a scan-result row into the editor's viewer at the row's specific weight,
    /// so arrow-key navigation in the results list flips through each matching (preset, weight)
    /// combo. Routes via <see cref="SelectedPreset"/>/<see cref="PreviewWeight"/> so the
    /// existing RefreshPreviewAsync path fires (loads NPC + applies deformation + triggers
    /// measurement refresh).</summary>
    internal void LoadScanResultInViewer(VM_PresetScanRow row)
    {
        if (row == null) return;
        LoadSliceInViewer(row.PresetLabel, row.Gender, row.Weight);
    }

    /// <summary>Loads one (preset, gender, weight) slice into the editor's viewer. Shared by the
    /// Match Presets rows, the Rules-tab rows and Show Spread cells; routes via
    /// <see cref="SelectedPreset"/>/<see cref="PreviewWeight"/>/<see cref="PreviewGender"/> so the
    /// existing RefreshPreviewAsync path loads the NPC, applies the deformation and refreshes
    /// the measurement readouts. No-op while scanning or when the preset is no longer listed.</summary>
    internal void LoadSliceInViewer(string presetLabel, Gender gender, int weight)
    {
        if (IsScanning) return;
        var ph = FindPresetPlaceHolder(presetLabel, gender);
        if (ph == null) return;

        PreviewGender = gender;
        PreviewWeight = weight;
        SelectedPreset = ph;
    }

    /// <summary>Opens a new Compare window with one (preset, gender, weight) slice loaded in pane A.
    /// The "3D" button on Show Spread and annotation Panel cells: a free-standing live viewer for
    /// the slice, leaving the editor's own viewer where it was. The editor's preview-NPC override
    /// carries over when it is for the slice's gender; otherwise the pane picks the configured
    /// default NPC for the slice's weight. No-op when the preset is no longer listed.</summary>
    internal void OpenSliceInCompare(string presetLabel, Gender gender, int weight)
    {
        var ph = FindPresetPlaceHolder(presetLabel, gender);
        if (ph?.AssociatedModel == null) return;

        var npc = gender == PreviewGender ? PreviewNpcOverride : FormKey.Null;
        BodySlideCompareLauncher.Open(
            _compareFactory,
            () => new BodySlideCompareSeed(gender, weight, npc, ph.AssociatedModel, ExcludeHiddenAndDisabled: true,
                BodyType: SelectedProfile?.BodyTypeName ?? SelectedBodyType),
            _logger);
    }

    /// <summary>Raised after <see cref="HideAndDisablePreset"/> excludes a preset, so open Show Spread
    /// windows can drop its slices.</summary>
    internal event Action<string, Gender>? PresetHiddenAndDisabled;

    /// <summary>Row-level "HD" action shared by every preset list in this editor: hides the preset and
    /// disables its random distribution (<see cref="VM_BodySlidePlaceHolder.HideAndDisable"/>), then
    /// drops its rows from the open lists in place (keeping scroll position and sort) rather than
    /// rebuilding them. Score badges and closest-assignment gaps pick up the smaller population's sigmas
    /// on the lists' next rebuild. The viewer's preset picker keeps the entry while it is the loaded
    /// preset, so the viewer isn't blanked under the user.</summary>
    internal void HideAndDisablePreset(string presetLabel, Gender gender)
    {
        var ph = FindPresetPlaceHolder(presetLabel, gender);
        if (ph == null) return;
        ph.HideAndDisable();

        bool IsTarget(string label, Gender g) => g == gender && string.Equals(label, presetLabel, StringComparison.Ordinal);
        RemoveWhere(MatchingPresets, r => IsTarget(r.PresetLabel, r.Gender));
        if (SelectedProfile != null) RemoveWhere(SelectedProfile.SelectedNodeMatchingPresets, r => IsTarget(r.PresetLabel, r.Gender));
        if (AnnotationTable != null) RemoveWhere(AnnotationTable.Rows, r => IsTarget(r.PresetLabel, r.Gender));
        if (!ReferenceEquals(SelectedPreset, ph))
        {
            AvailablePresets.Remove(ph);
            FilteredPresets.Remove(ph);
        }
        PresetHiddenAndDisabled?.Invoke(presetLabel, gender);
    }

    private static void RemoveWhere<T>(ObservableCollection<T> collection, Func<T, bool> predicate)
    {
        for (int i = collection.Count - 1; i >= 0; i--)
        {
            if (predicate(collection[i])) collection.RemoveAt(i);
        }
    }

    private VM_BodySlidePlaceHolder? FindPresetPlaceHolder(string presetLabel, Gender gender)
    {
        var menu = _oBodyVM?.Invoke()?.BodySlidesUI;
        if (menu == null) return null;
        var source = gender == Gender.Male ? menu.BodySlidesMale : menu.BodySlidesFemale;
        foreach (var p in source)
        {
            if (p?.AssociatedModel?.Label == presetLabel) return p;
        }
        return null;
    }

    /// <summary>Opens a <see cref="Window_BodyTypeSpread"/> for <paramref name="category"/> on the
    /// selected profile. Like <see cref="OpenMeasurementHistogramAsync"/>, drives a scan first when
    /// the measurement cache is stale or empty, and re-derives descriptors (CPU only) when only the
    /// rules changed. Renders reuse the NPC currently loaded in the editor's viewer, so the preview
    /// must be showing the body type's gender. Non-modal; several windows may be open at once.
    /// With <paramref name="sampleMode"/>, each row shows a random draw of its members instead of the
    /// statistics (the Rules tab's Show Sample on a Category node).</summary>
    public async System.Threading.Tasks.Task OpenSpreadAsync(string category, bool sampleMode = false)
    {
        var profile = SelectedProfile;
        if (profile == null || string.IsNullOrEmpty(category) || IsScanning) return;

        string windowName = sampleMode ? "Show Sample" : "Show Spread";
        var prepared = await PrepareThumbnailWindowAsync(profile, windowName);
        if (prepared == null) return;
        var (gender, scenes) = prepared.Value;

        VM_BodyTypeSpread? vm = null;
        try
        {
            vm = new VM_BodyTypeSpread(this, profile, category, gender, scenes, CharacterViewer, _characterViewerFactory,
                PresetLookupFor(gender), _logger, sampleMode);
            var window = new Window_BodyTypeSpread { DataContext = vm };
            window.Owner = System.Windows.Application.Current?.MainWindow;
            window.Show();
        }
        catch (Exception ex)
        {
            // The VM starts rendering and hooks the editor on construction: release it when the
            // window never came up to own it.
            vm?.Dispose();
            _logger?.LogError($"Failed to open the {windowName} window: " + ExceptionLogger.GetExceptionStack(ex));
        }
    }

    /// <summary>Opens a <see cref="Window_DescriptorSample"/>: a random sample of the slices that carry
    /// <paramref name="category"/> = <paramref name="value"/> on the selected profile, rendered side by
    /// side. Same preamble as Show Spread. Non-modal; several windows may be open at once.</summary>
    internal async System.Threading.Tasks.Task OpenDescriptorSampleAsync(string category, string value)
    {
        var profile = SelectedProfile;
        if (profile == null || string.IsNullOrEmpty(category) || string.IsNullOrEmpty(value) || IsScanning) return;

        var prepared = await PrepareThumbnailWindowAsync(profile, "Show Sample");
        if (prepared == null) return;
        var (gender, scenes) = prepared.Value;

        VM_DescriptorSample? vm = null;
        try
        {
            vm = new VM_DescriptorSample(this, profile, category, value, gender, scenes, CharacterViewer, _characterViewerFactory,
                PresetLookupFor(gender), _logger);
            var window = new Window_DescriptorSample { DataContext = vm };
            window.Owner = System.Windows.Application.Current?.MainWindow;
            window.Show();
        }
        catch (Exception ex)
        {
            // The VM starts rendering and hooks the editor on construction: release it when the
            // window never came up to own it.
            vm?.Dispose();
            _logger?.LogError("Failed to open the Show Sample window: " + ExceptionLogger.GetExceptionStack(ex));
        }
    }

    /// <summary>The shared preamble of the offscreen-thumbnail windows (Show Spread, the annotation
    /// queue's Panel): drives a scan first when <paramref name="profile"/>'s measurement cache is stale
    /// or empty, re-derives descriptors (CPU only) when only the rules changed, and returns the body
    /// type's gender plus the scenes to render on. The base scene is the editor viewer's, when it shows
    /// that gender, else the configured default preview NPC's; on top of it each weight slot of the
    /// per-weight preview table gets its own NPC (<see cref="BuildThumbnailSceneSetAsync"/>). Null
    /// (after telling the user why) when there is no data or no NPC. <paramref name="windowName"/>
    /// names the window in those messages.</summary>
    internal async System.Threading.Tasks.Task<(Gender Gender, ThumbnailSceneSet Scenes)?> PrepareThumbnailWindowAsync(
        VM_BodyTypeProfile profile, string windowName, bool confirmScan = false,
        IReadOnlySet<(string PresetLabel, Gender Gender, int Weight)>? onlySlices = null)
    {
        // Scoped (worklist-only): only the window's own slices need current values.
        bool needsScan = onlySlices != null
            ? !profile.AreSlicesCurrent(onlySlices)
            : profile.MeasurementCacheStale || profile.MeasurementCache.Count == 0;
        if (needsScan)
        {
            // With confirmScan, say why a scan is needed and let the user decline it: a scan can
            // take minutes and cannot be cancelled once started (e.g. right after adding measurements).
            if (confirmScan)
            {
                string why = onlySlices != null
                    ? $"{onlySlices.Count(s => !profile.AreSlicesCurrent(new[] { s }))} of the worklist's {onlySlices.Count} slice(s) lack current measurements; only those will be scanned."
                    : profile.MeasurementCache.Count == 0
                    ? "No measurements are cached for this profile yet."
                    : "The cached measurements are out of date (" + profile.DescribeStaleReason() + ").";
                bool scan = MessageWindow.DisplayNotificationYesNo(
                    "Scan presets?",
                    why + Environment.NewLine + Environment.NewLine
                    + windowName + " needs current measurements. Scan the presets now? Only missing or "
                    + "out-of-date values are computed, but a large preset collection can still take a while, "
                    + "and the scan cannot be cancelled once started.");
                if (!scan) return null;
            }
            await RunScanAsync(onlySlices);
            if (profile.MeasurementCache.Count == 0)
            {
                MessageWindow.DisplayNotificationOK(
                    $"No data for {windowName}",
                    "The scan returned no (preset, weight) entries — check that this profile's Body Type matches at least one preset's SliderGroup.");
                return null;
            }
        }
        if (profile.ScanResultsStale)
        {
            profile.RebuildScanResultsFromCache(profile.DumpToModel(), includeDrafts: true);
        }

        var gender = ResolveBodyTypeGender(profile);
        var scene = CharacterViewer?.TryGetSceneInputsSnapshot();
        if (scene == null || PreviewGender != gender)
        {
            // Nothing (or the other gender) is loaded: fall back to the configured default
            // preview NPC for the body type's gender rather than making the user preview first.
            scene = await LoadDefaultPreviewNpcAsync(gender);
            if (scene == null)
            {
                MessageWindow.DisplayNotificationOK(
                    $"{windowName} needs a preview NPC",
                    $"No {gender} preview NPC is configured in the OBody Misc settings' per-weight table, so there is no NPC to render the presets on. Set one there, or preview a {gender} preset in this editor, then try again.");
                return null;
            }
        }
        return (gender, await BuildThumbnailSceneSetAsync(scene, gender, windowName));
    }

    /// <summary>Gives each weight slot of the per-weight preview table its own scene, so a tile at
    /// weight W renders on the NPC configured for W. A FaceGen head is baked with its neck fitted to
    /// its NPC's weight and is not re-fitted afterwards (in the game or here), so one NPC under every
    /// weight's body leaves a neck seam on the tiles far from that NPC's weight.
    /// <para>Only mesh paths are resolved (through the shared preview cache, off the UI thread); the
    /// editor's viewer is not touched. Everything else is copied from <paramref name="baseScene"/>.
    /// With an explicit <see cref="PreviewNpcOverride"/> the user chose one NPC for every weight, so
    /// the set is the base scene alone. A slot with no NPC, or whose NPC does not resolve, is left
    /// out and falls back to the nearest slot that has one.</para></summary>
    private async System.Threading.Tasks.Task<ThumbnailSceneSet> BuildThumbnailSceneSetAsync(
        SceneInputsSnapshot baseScene, Gender gender, string windowName)
    {
        var table = _patcherState?.OBodySettings?.PreviewNpcs?.WeightPreviewNpcs;
        if (!PreviewNpcOverride.IsNull || table == null) return new ThumbnailSceneSet(baseScene);

        var npcByWeight = new Dictionary<int, FormKey>();
        foreach (int weight in table.Keys.ToList())
        {
            var npc = ResolvePreviewNpcForSlice(gender, weight);
            if (!npc.IsNull) npcByWeight[weight] = npc;
        }
        if (npcByWeight.Count == 0) return new ThumbnailSceneSet(baseScene);

        var cache = _previewCache;
        var failures = new List<string>();
        var pathsByWeight = await System.Threading.Tasks.Task.Run(() =>
        {
            var resolved = new Dictionary<int, ResolvedNpcMeshPaths>();
            foreach (var (weight, npc) in npcByWeight)
            {
                try
                {
                    // Same identity shape the viewer's LoadNpcAsync uses, so both share cache entries.
                    var paths = cache.GetOrResolveMeshPaths(new NpcIdentity(npc.ToString(), npc.ToString()));
                    if (paths != null) resolved[weight] = paths;
                    else failures.Add($"W{weight} ({npc}): no mesh paths");
                }
                catch (Exception ex)
                {
                    failures.Add($"W{weight} ({npc}): {ex.GetType().Name}: {ex.Message}");
                }
            }
            return resolved;
        });

        var scenes = new Dictionary<int, SceneInputsSnapshot>();
        foreach (var (weight, paths) in pathsByWeight)
        {
            // The head override belongs to the base scene's NPC, not to this one.
            scenes[weight] = baseScene with { MeshPaths = paths, OverrideHeadMeshAbsolutePath = null };
        }

        _logger?.LogMessage($"{windowName}: per-weight preview NPCs for weight(s) "
            + (scenes.Count > 0 ? string.Join(", ", scenes.Keys.OrderBy(w => w)) : "none")
            + "; any other weight uses the nearest of these"
            + (failures.Count > 0 ? ". Not resolved: " + string.Join("; ", failures) : "") + ".");
        return new ThumbnailSceneSet(baseScene, scenes);
    }

    /// <summary>Clears the stale flags after a successful scan. A full scan makes the whole cache current
    /// (and captures the baseline edit-then-revert detection compares against); a scoped scan only made
    /// its own slices current, so the cache's state is re-derived from its contents instead.</summary>
    private void MarkScanCurrent(VM_BodyTypeProfile profile, bool scoped)
    {
        if (scoped)
        {
            profile.RevalidateMeasurementCacheFromContents();
            ScanCacheStale = profile.MeasurementCacheStale;
            return;
        }
        profile.MeasurementCacheStale = false;
        profile.CaptureMeasurementCacheBaseline();
        ScanCacheStale = false;
    }

    /// <summary>Resolves annotation-worklist cases to the (preset, gender, weight) slices a scan would
    /// produce for them: presets of this profile's body type (SliderGroup match, hidden-and-disabled
    /// skipped, exactly as the scan picks its targets), matched case-insensitively by label like the
    /// queue's List mode; a case without a weight means every default weight slot, a case without a
    /// gender either gender. Labels come back in the preset list's own spelling.</summary>
    internal HashSet<(string PresetLabel, Gender Gender, int Weight)> ResolveWorklistSlices(IEnumerable<AnnotationCase> cases)
    {
        var result = new HashSet<(string, Gender, int)>();
        var profile = SelectedProfile;
        var menu = _oBodyVM?.Invoke()?.BodySlidesUI;
        if (profile == null || menu == null || cases == null) return result;
        var weightSlots = _patcherState?.OBodySettings?.DefaultWeightSlots?.ToList();
        if (weightSlots == null || weightSlots.Count == 0) weightSlots = new List<int> { 0, 100 };

        var bodyType = profile.BodyTypeName?.Trim() ?? "";
        var byLabel = new Dictionary<string, List<(string Label, Gender Gender)>>(StringComparer.OrdinalIgnoreCase);
        void AddPresets(IEnumerable<VM_BodySlidePlaceHolder> source, Gender gender)
        {
            foreach (var ph in source)
            {
                if (!IsScanTarget(ph, bodyType)) continue;
                var label = ph.AssociatedModel.Label ?? "";
                if (!byLabel.TryGetValue(label, out var list)) byLabel[label] = list = new();
                list.Add((label, gender));
            }
        }
        AddPresets(menu.BodySlidesMale, Gender.Male);
        AddPresets(menu.BodySlidesFemale, Gender.Female);

        foreach (var c in cases)
        {
            if (c == null || string.IsNullOrEmpty(c.PresetLabel) || !byLabel.TryGetValue(c.PresetLabel.Trim(), out var matches)) continue;
            foreach (var (label, gender) in matches)
            {
                if (c.Gender.HasValue && c.Gender.Value != gender) continue;
                foreach (int w in weightSlots)
                {
                    if (!c.Weight.HasValue || c.Weight.Value == w) result.Add((label, gender, w));
                }
            }
        }
        return result;
    }

    /// <summary>Resolves a preset label to its BodySlide setting in <paramref name="gender"/>'s preset
    /// list, for the thumbnail windows' renders. Null once the preset has left the list.</summary>
    internal Func<string, BodySlideSetting?> PresetLookupFor(Gender gender)
        => label => FindPresetPlaceHolder(label, gender)?.AssociatedModel;

    /// <summary>Opens the annotation queue's Panel (<see cref="Window_AnnotationPanel"/>): the queue's
    /// slices for <paramref name="category"/> side by side, sorted by a metric, each with a value
    /// selector that saves through <paramref name="queue"/>. Same preamble as Show Spread.
    /// Non-modal.</summary>
    internal async System.Threading.Tasks.Task OpenAnnotationPanelAsync(VM_AnnotationQueue queue, string category)
    {
        var profile = SelectedProfile;
        if (profile == null || string.IsNullOrEmpty(category) || IsScanning) return;

        var prepared = await PrepareThumbnailWindowAsync(profile, "The annotation panel", confirmScan: true,
            onlySlices: queue.WorklistScanScope());
        if (prepared == null) return;
        var (gender, scenes) = prepared.Value;

        // The preamble can scan, which reloads the table and drops the queue: re-check before
        // snapshotting its slices.
        if (!ReferenceEquals(SelectedProfile, profile) || !queue.HasQueue
            || !string.Equals(queue.TargetCategory, category, StringComparison.Ordinal))
        {
            MessageWindow.DisplayNotificationOK("Queue changed",
                "The annotation queue was rebuilt or cleared while the panel was preparing. Build the queue again, then reopen the panel.");
            return;
        }

        VM_AnnotationPanel? vm = null;
        try
        {
            vm = new VM_AnnotationPanel(this, queue, profile, category, gender, scenes, CharacterViewer, _characterViewerFactory,
                PresetLookupFor(gender), _logger);
            var window = new Window_AnnotationPanel { DataContext = vm };
            window.Owner = System.Windows.Application.Current?.MainWindow;
            window.Show();
        }
        catch (Exception ex)
        {
            // The VM starts rendering and hooks the queue / editor on construction: release it when
            // the window never came up to own it.
            vm?.Dispose();
            _logger?.LogError("Failed to open the annotation panel: " + ExceptionLogger.GetExceptionStack(ex));
        }
    }

    /// <summary>Loads the default preview NPC for <paramref name="gender"/> into the editor's viewer
    /// and returns its scene snapshot, for Show Spread when no suitable preview is loaded. Uses the
    /// OBody per-weight preview table (the same source <see cref="RefreshPreviewAsync"/> uses),
    /// taking the configured weight nearest <see cref="PreviewWeight"/> that names an NPC of that
    /// gender. Null when the table has none or the load fails. Bumps the preview generation first
    /// so an in-flight preview refresh can't apply its deformation on top of this NPC.</summary>
    private async System.Threading.Tasks.Task<SceneInputsSnapshot?> LoadDefaultPreviewNpcAsync(Gender gender)
    {
        if (CharacterViewer == null || lk == null) return null;
        var table = _patcherState?.OBodySettings?.PreviewNpcs?.WeightPreviewNpcs;
        if (table == null) return null;

        FormKey npc = FormKey.Null;
        foreach (var kv in table.OrderBy(kv => Math.Abs(kv.Key - PreviewWeight)).ThenBy(kv => kv.Key))
        {
            if (kv.Value == null) continue;
            var candidate = gender == Gender.Female ? kv.Value.FemaleNpc : kv.Value.MaleNpc;
            if (!candidate.IsNull)
            {
                npc = candidate;
                break;
            }
        }
        if (npc.IsNull) return null;

        try
        {
            _refreshPreviewGeneration++;
            await CharacterViewer.LoadNpcAsync(npc, lk);
            return CharacterViewer.TryGetSceneInputsSnapshot();
        }
        catch (Exception ex)
        {
            _logger?.LogError("Show Spread: loading the default preview NPC failed: " + ExceptionLogger.GetExceptionStack(ex));
            return null;
        }
    }

    /// <summary>Gender of the body type <paramref name="profile"/> targets, from the body type
    /// registry entry named by <see cref="VM_BodyTypeProfile.BodyTypeName"/>. Falls back to the
    /// majority gender in the measurement cache, then to <see cref="PreviewGender"/>, for a
    /// profile whose body type isn't registered.</summary>
    private Gender ResolveBodyTypeGender(VM_BodyTypeProfile profile)
    {
        string bodyType = profile.BodyTypeName?.Trim() ?? "";
        var entry = _patcherState?.OBodySettings?.BodyTypeRegistry?
            .FirstOrDefault(e => e != null && string.Equals(e.Name?.Trim(), bodyType, StringComparison.OrdinalIgnoreCase));
        if (entry != null) return entry.Gender;

        if (profile.MeasurementCache.Count > 0)
        {
            return profile.MeasurementCache.Keys
                .GroupBy(k => k.Gender)
                .OrderByDescending(g => g.Count())
                .First().Key;
        }
        return PreviewGender;
    }

    /// <summary>The single descriptor Category the Match Presets filter is narrowed to, or null when
    /// the filter selects nothing or spans several Categories.</summary>
    private string? GetMatchPresetsFilterCategory()
    {
        var categories = (DescriptorFilter?.DumpToHashSet() ?? new HashSet<BodyShapeDescriptor.LabelSignature>())
            .Select(s => s.Category)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return categories.Count == 1 ? categories[0] : null;
    }

    /// <summary>The Category of the Rules-tab tree selection (a Category node or one of its values).</summary>
    private static string? GetRuleTreeCategory(VM_BodyTypeProfile? profile) => profile?.SelectedRuleTreeNode switch
    {
        VM_RuleTreeValueNode v => v.Category,
        VM_RuleTreeCategoryNode c => c.Category,
        _ => null,
    };

    /// <summary>Loads a Rules-tab matching-preset row into the viewer. Mirrors
    /// <see cref="LoadScanResultInViewer"/> but takes the simpler
    /// <see cref="VM_RuleNodeMatchRow"/> type. Same routing (SelectedPreset + PreviewWeight +
    /// PreviewGender) so the existing RefreshPreviewAsync path handles the NPC load + the
    /// BodySlide deformation.</summary>
    internal void LoadRuleNodeMatchInViewer(VM_RuleNodeMatchRow row)
    {
        if (row == null) return;
        LoadSliceInViewer(row.PresetLabel, row.Gender, row.Weight);
    }

    /// <summary>Currently-attached profile for the Rules-tab matching-preset row signal.
    /// Tracks the prior subscription so it can be torn down before subscribing to the new
    /// profile in <see cref="AttachRuleNodeMatchRowHandler"/>.</summary>
    private VM_BodyTypeProfile? _ruleNodeRowProfile;

    /// <summary>Wires (or rewires) a PropertyChanged subscription on the supplied profile so
    /// that the editor reacts to <see cref="VM_BodyTypeProfile.SelectedNodeMatchRow"/>
    /// assignments by loading the slice in the viewer. Called from the SelectedProfile
    /// branch above on every profile swap. Safe to call with null.</summary>
    private void AttachRuleNodeMatchRowHandler(VM_BodyTypeProfile? profile)
    {
        if (_ruleNodeRowProfile != null)
        {
            _ruleNodeRowProfile.PropertyChanged -= OnRuleNodeMatchProfilePropertyChanged;
        }
        _ruleNodeRowProfile = profile;
        if (profile != null)
        {
            profile.PropertyChanged += OnRuleNodeMatchProfilePropertyChanged;
        }
    }

    /// <summary>Reacts to <see cref="VM_BodyTypeProfile.SelectedNodeMatchRow"/> changes on
    /// the currently-attached profile. Same auto-preview semantics as the Match Presets
    /// tab's SelectedMatchRow handler — arrow-key navigation in the list loads each slice
    /// in turn. Guarded against the IsScanning case so a click during a scan can't race.</summary>
    private void OnRuleNodeMatchProfilePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(VM_BodyTypeProfile.SelectedNodeMatchRow)) return;
        if (sender is not VM_BodyTypeProfile profile) return;
        if (!ReferenceEquals(profile, SelectedProfile)) return;
        var row = profile.SelectedNodeMatchRow;
        if (row == null || IsScanning) return;
        LoadRuleNodeMatchInViewer(row);
    }

    /// <summary>Cancels an in-flight scan. Safe to call when no scan is running.</summary>
    public void CancelScan() => _scanCts?.Cancel();

    /// <summary>Bound to Ctrl+C on the Match Presets tab. Writes "{PresetLabel} ({Weight})"
    /// for the currently-selected scan row to the system clipboard. Format mirrors the row's
    /// display text minus the (Gender) qualifier so the result is a clean preset reference.
    /// No-op when no row is selected — the caller's canExecute already gates this.</summary>
    private void CopySelectedMatchToClipboard()
    {
        var row = SelectedMatchRow;
        if (row == null) return;
        try
        {
            string text = (row.PresetLabel ?? "") + " (" + row.Weight + ")";
            System.Windows.Clipboard.SetText(text);
            _logger?.LogMessage("BodyTypeProfileEditor: copied '" + text + "' to clipboard.");
        }
        catch (Exception ex)
        {
            _logger?.LogError("CopySelectedMatchToClipboard failed: " + ex.Message);
        }
    }

    /// <summary>Bottom-section VM for the new Label-then-Suggest tab. Owns the preset
    /// annotation table, scan state, and column visibility prefs.</summary>
    public VM_PresetAnnotationTable AnnotationTable { get; }

    /// <summary>Top-section VM for the new Label-then-Suggest tab. Hosts the descriptor menu
    /// in annotation mode and two-way syncs with <see cref="VM_PresetAnnotationTable.SelectedRow"/>
    /// so picking a row in the table reloads the menu's checks for that slice.</summary>
    public VM_PresetAnnotationEditor AnnotationEditor { get; }

    /// <summary>Annotation queue: serves (preset, gender, weight) slices one at a time under a
    /// sampling policy so the user can label without hunting rows. Drives the annotation editor and
    /// the viewer by moving <see cref="VM_PresetAnnotationTable.SelectedRow"/>; owns no rows of its
    /// own and never reorders the table.</summary>
    public VM_AnnotationQueue AnnotationQueue { get; }

    /// <summary>Phase 5 panel: ranks profile measurements by how well they discriminate
    /// between annotated descriptor-value groups. Output (curated by the user) feeds Phase 6's
    /// rule synthesis.</summary>
    public VM_SuggestMeasurementsPanel SuggestMeasurements { get; }

    /// <summary>Phase 6 panel: synthesizes draft <see cref="MeasurementRule"/>s from the
    /// curated measurement list and the user's annotations. Accepted rules land in the
    /// active profile's Rules collection with IsDraft = true.</summary>
    public VM_SuggestRulesPanel SuggestRules { get; }

    /// <summary>Internal accessor so the new annotation table can iterate the same preset list
    /// as Match Presets without re-implementing the lazy <c>_oBodyVM</c> resolution.</summary>
    internal VM_BodySlidesMenu GetBodySlidesMenu() => _oBodyVM?.Invoke()?.BodySlidesUI;

    /// <summary>(Label, gender) of presets that are hidden AND disabled in the BodySlides menu. These are
    /// kept out of every preset list this editor shows, out of the scan, and out of the cache staleness
    /// checks. The measurement cache and ScanResults still hold their slices; only the views filter them,
    /// so restoring a preset needs no rescan — unless a measurement changed while it was hidden, in which
    /// case its entry is incomplete and the cache reads stale again until a scan fills it.</summary>
    internal HashSet<(string Label, Gender Gender)> GetExcludedPresetKeys()
        => GetBodySlidesMenu()?.GetHiddenAndDisabledPresetKeys() ?? new HashSet<(string, Gender)>();

    /// <summary>True when a profile scan for <paramref name="bodyType"/> measures this preset: it is not
    /// hidden-and-disabled, and it fits the body type (<see cref="BodySlideSetting.FitsBodyType"/>: its SliderGroup
    /// or one of its CompatibleBodyTypes; any preset when the body type is blank). The one predicate behind the scan's target list, the worklist slice resolver and the
    /// cache staleness checks, so that a scan can always clear what the checks report.</summary>
    internal static bool IsScanTarget(VM_BodySlidePlaceHolder? ph, string bodyType)
        => ph?.AssociatedModel != null
           && !ph.IsHiddenAndDisabled
           && (bodyType.Length == 0
               || ph.AssociatedModel.FitsBodyType(bodyType));

    /// <summary>(Label, gender) of every preset a scan of a profile with <paramref name="bodyTypeName"/>
    /// measures (see <see cref="IsScanTarget"/>). Null when the BodySlides menu is unavailable or holds
    /// no presets yet: the staleness checks then judge every entry rather than none.</summary>
    internal HashSet<(string Label, Gender Gender)>? GetScanTargetPresetKeys(string? bodyTypeName)
    {
        var menu = GetBodySlidesMenu();
        if (menu == null || (menu.BodySlidesMale.Count == 0 && menu.BodySlidesFemale.Count == 0)) return null;
        var bodyType = bodyTypeName?.Trim() ?? "";
        var keys = new HashSet<(string, Gender)>();
        foreach (var ph in menu.BodySlidesMale)
            if (IsScanTarget(ph, bodyType)) keys.Add((ph.AssociatedModel.Label ?? "", Gender.Male));
        foreach (var ph in menu.BodySlidesFemale)
            if (IsScanTarget(ph, bodyType)) keys.Add((ph.AssociatedModel.Label ?? "", Gender.Female));
        return keys;
    }

    /// <summary>Assembles everything the classifier's external-descriptor seeding needs for one
    /// derive operation (see <see cref="BodySlideMeasurementEvaluator.CollectExternalDescriptors"/>).
    /// The slider classification rules and the descriptor universe come from the LIVE OBody VMs
    /// when available (<c>AnnotatorUI.DumpToModel()</c> / <c>DescriptorUI.DumpToViewModels()</c> —
    /// they hold unsaved edits, so a slider rule the user is still drafting counts immediately),
    /// falling back to the persisted <see cref="PatcherState"/> models otherwise. The VM dump wins
    /// even when empty (deleting every slider rule must not resurrect the stale persisted copy);
    /// the one transiently-wrong window — OBody hydration rebuilds this editor's scan results
    /// before <c>AnnotatorUI.CopyInFromModel()</c> has filled the annotator VM — is invisible,
    /// because <see cref="RefreshCrossMenuStateOnShow"/> re-derives on menu entry before anything
    /// is displayed. Build once per bulk operation — the rules dump and the preset lookup each
    /// sweep their source collections. <paramref name="includePresetLookup"/> = false skips the
    /// (label, gender) → preset map for callers that already hold their preset model directly.</summary>
    internal ExternalDescriptorSeedContext BuildExternalDescriptorSeedContext(bool includePresetLookup = true)
    {
        var context = new ExternalDescriptorSeedContext();
        var oBody = _oBodyVM?.Invoke();

        if (includePresetLookup)
        {
            var menu = oBody?.BodySlidesUI;
            if (menu != null)
            {
                // First entry wins on duplicate labels — the same policy as the label-based preset
                // lookups elsewhere (e.g. VM_PresetAnnotationTable.LoadRowInViewer).
                foreach (var ph in menu.BodySlidesMale)
                {
                    var m = ph?.AssociatedModel;
                    if (m == null) continue;
                    context.PresetModelLookup.TryAdd((m.Label ?? "", Gender.Male), m);
                }
                foreach (var ph in menu.BodySlidesFemale)
                {
                    var m = ph?.AssociatedModel;
                    if (m == null) continue;
                    context.PresetModelLookup.TryAdd((m.Label ?? "", Gender.Female), m);
                }
            }
        }

        return context;
    }

    /// <summary>Wrapper around <see cref="Logger.LogError"/> so the new annotation table doesn't
    /// need a private logger reference. Mirrors the pattern <see cref="RunScanAsync"/> uses
    /// inline.</summary>
    internal void LogScanError(Exception ex)
    {
        _logger?.LogError("BodyTypeProfile annotation scan failed: " + ExceptionLogger.GetExceptionStack(ex));
    }

    /// <summary>Pre-flight helper: when the viewer's scene is empty (first-open / context loss /
    /// reset), auto-load the configured preview NPC for <paramref name="gender"/> so the scan
    /// has a base mesh to deform. Returns true when the scene is ready to scan, false when no
    /// preview NPC is configured or the load did not commit a renderable scene.
    /// <para>Mirrors the pre-flight block inside <see cref="RunScanAsync"/> so both the legacy
    /// Match Presets scan and the new annotation-table scan share the same recovery path.</para></summary>
    /// <summary>
    /// The preview NPC a (gender, weight) slice would load, using the same policy
    /// <see cref="RefreshPreviewAsync"/> applies: an explicit <see cref="PreviewNpcOverride"/> wins,
    /// otherwise the per-weight pair configured in OBody Misc Settings. Returns
    /// <see cref="FormKey.Null"/> when no NPC is configured for that slot, which is a normal state
    /// rather than an error.
    /// <para>Exposed so the annotation queue can tell whether advancing to the next slice will
    /// cost a full scene rebuild (different NPC) or short-circuit inside the viewer (same NPC), and
    /// so it can prewarm the former.</para>
    /// </summary>
    internal FormKey ResolvePreviewNpcForSlice(Gender gender, int weight)
    {
        if (!PreviewNpcOverride.IsNull) return PreviewNpcOverride;
        var preview = _patcherState?.OBodySettings?.PreviewNpcs;
        if (preview == null) return FormKey.Null;
        if (!preview.WeightPreviewNpcs.TryGetValue(weight, out var pair) || pair == null) return FormKey.Null;
        return gender == Gender.Female ? pair.FemaleNpc : pair.MaleNpc;
    }

    /// <summary>
    /// Warms the preview NPC for a (gender, weight) slice in the background without disturbing the
    /// current scene. Called by the annotation queue for the slice it will serve next while the
    /// user is still judging the current one -- the NIF parse and texture decode are the real
    /// per-slice cost, and the viewer short-circuits its load when the NPC is unchanged, so this
    /// only does work at a weight boundary.
    /// <para>Best-effort: a null NPC, a missing viewer, or a prewarm failure all resolve to "no
    /// prefetch happened", which costs latency on the next advance and nothing else.</para>
    /// </summary>
    internal System.Threading.Tasks.Task PrefetchPreviewNpcAsync(Gender gender, int weight, System.Threading.CancellationToken ct)
    {
        var viewer = CharacterViewer;
        if (viewer == null || lk == null) return System.Threading.Tasks.Task.CompletedTask;
        var npc = ResolvePreviewNpcForSlice(gender, weight);
        if (npc.IsNull) return System.Threading.Tasks.Task.CompletedTask;
        return viewer.PrewarmNpcAsync(npc, lk, ct);
    }

    internal async System.Threading.Tasks.Task<bool> EnsurePreviewNpcLoadedAsync(Gender gender, System.Threading.CancellationToken ct)
    {
        var viewer = CharacterViewer;
        if (viewer == null) return false;
        if (viewer.GetCurrentShapeVertexCounts().Count > 0) return true;

        if (lk == null) return false;
        var previewSettings = _patcherState?.OBodySettings?.PreviewNpcs;
        FormKey loadNpc = FormKey.Null;
        if (previewSettings != null)
        {
            if (previewSettings.WeightPreviewNpcs.TryGetValue(PreviewWeight, out var pair) && pair != null)
            {
                loadNpc = gender == Gender.Female ? pair.FemaleNpc : pair.MaleNpc;
            }
            // Fall back to any configured weight slot for the same gender.
            if (loadNpc.IsNull)
            {
                foreach (var kv in previewSettings.WeightPreviewNpcs)
                {
                    if (kv.Value == null) continue;
                    var candidate = gender == Gender.Female ? kv.Value.FemaleNpc : kv.Value.MaleNpc;
                    if (!candidate.IsNull) { loadNpc = candidate; break; }
                }
            }
        }

        if (loadNpc.IsNull) return false;

        await viewer.LoadNpcAsync(loadNpc, lk);

        // LoadNpcAsync returns once the scene is queued; the GL upload lands on the next
        // ProcessPendingScene tick. Poll until shapes appear (60 × 50ms = 3s ceiling).
        int waitTicks = 0;
        while (viewer.GetCurrentShapeVertexCounts().Count == 0 && waitTicks++ < 60 && !ct.IsCancellationRequested)
        {
            await System.Threading.Tasks.Task.Delay(50);
        }
        return viewer.GetCurrentShapeVertexCounts().Count > 0;
    }

    /// <summary>
    /// Measures one measurement on just <paramref name="rows"/>, headless (no viewer drive), for a window
    /// that needs values the cache lacks -- the annotation Panel sorting by a measurement that is disabled
    /// or was added since the last scan. <b>Transient:</b> nothing is written to the profile's measurement
    /// cache (in memory or on disk); the caller keeps the values for as long as it needs them.
    ///
    /// <para>The measurement is evaluated even when disabled: it is enabled on a private copy of the
    /// profile model (a ratio's operands then become active with it). Regions are baked once per weight
    /// on the UI thread, as the Match Presets scan does.</para>
    ///
    /// <para>Returns one value per row, in order (null where the evaluator could not compute it), or null
    /// overall when no measurement was possible (no preview NPC, no headless deformer, cancelled, or an
    /// evaluator error -- logged). Must be called on the UI thread.</para>
    /// </summary>
    internal async System.Threading.Tasks.Task<float?[]?> MeasureTransientAsync(
        VM_BodyTypeProfile profile, string measurementName,
        IReadOnlyList<(BodySlideSetting Preset, Gender Gender, int Weight)> rows,
        IProgress<int>? progress, System.Threading.CancellationToken ct)
    {
        if (profile == null || string.IsNullOrEmpty(measurementName) || rows == null || rows.Count == 0) return null;
        var viewer = CharacterViewer;
        if (viewer == null) return null;
        if (!await EnsurePreviewNpcLoadedAsync(rows[0].Gender, ct)) return null;
        if (ct.IsCancellationRequested) return null;

        // Private copy: enabling the requested measurement must not touch the live profile.
        var model = JSONhandler<BodyTypeProfile>.CloneViaJSON(profile.DumpToModel());
        var def = model.Measurements?.FirstOrDefault(m => m != null && string.Equals(m.Name, measurementName, StringComparison.Ordinal));
        if (def == null) return null;
        def.Enabled = true;

        var scan = HeadlessMeasurementScan.TryCreate(viewer, model, rows.Select(r => r.Preset));
        if (scan == null)
        {
            _logger?.LogMessage($"Transient measurement of '{measurementName}': headless measurement unavailable for the current scene "
                + "(no deformable shape the profile references, scene mid-rebuild, or BodySlide disabled).");
            return null;
        }

        Dictionary<int, Dictionary<string, RegionVolumeEvaluator.ResolvedRegion>>? regionsByWeight = null;
        if (BodySlideMeasurementEvaluator.NeedsResolvedRegions(model))
        {
            regionsByWeight = new();
            foreach (int w in rows.Select(r => r.Weight).Distinct())
            {
                if (ct.IsCancellationRequested) return null;
                if (viewer.GetCurrentShapeVertexCounts().Count == 0) return null; // viewer unloaded mid-prep
                regionsByWeight[w] = RegionVolumeEvaluator.ResolveRegions(
                    model.Regions,
                    shape => viewer.BodyShape().GetZeroedShapePositions(shape, w),
                    shape => viewer.GetShapeIndices(shape),
                    logMisses: msg => _logger?.LogMessage($"{msg} (transient measurement @ weight {w})"));
            }
        }

        var allow = new HashSet<string>(StringComparer.Ordinal) { measurementName };
        var scanRows = rows.Select(r => new HeadlessMeasurementScan.Row(r.Preset, r.Gender, r.Weight, allow)).ToList();
        Exception? error = null;
        var results = await System.Threading.Tasks.Task.Run(() => scan.Run(scanRows, regionsByWeight, ct, progress, out error));
        if (error != null)
        {
            _logger?.LogError($"Transient measurement of '{measurementName}' failed: " + ExceptionLogger.GetExceptionStack(error));
        }
        if (ct.IsCancellationRequested) return null;

        return results.Select(r => r != null && r.Measurements.TryGetValue(measurementName, out var v) ? (float?)v : null).ToArray();
    }
}

/// <summary>
/// Single-profile editor. Owns sub-collections for key vertices, measurements, rules, and
/// labeled examples. Knows how to compute live measurement values against an attached viewer's
/// current mesh state via <see cref="VM_CharacterViewer.TryGetCurrentVertex"/>.
/// </summary>
/// <summary>Inputs for one external-descriptor seeding operation, assembled by
/// <see cref="VM_BodyTypeProfileEditor.BuildExternalDescriptorSeedContext"/> and threaded through
/// the classifier derive paths so bulk callers (scan rebuilds, match-set sweeps) pay the VM dumps
/// and the preset sweep once instead of per cache key. An empty/default context degrades to
/// "no seeds" — the pre-seeding classifier behavior.</summary>
public sealed class ExternalDescriptorSeedContext
{
    /// <summary>Resolves a measurement-cache key's (PresetLabel, Gender) back to its preset model.
    /// Empty when the BodySlides menu isn't available (startup hydration, tests) or when the
    /// builder was asked to skip it.</summary>
    public Dictionary<(string PresetLabel, Gender Gender), BodySlideSetting> PresetModelLookup { get; } = new();

    /// <summary>Slider values of the key's preset at the key's weight, for Slider-kind conditions.
    /// Null when the preset can't be resolved (its Slider conditions then fail).</summary>
    public SliderSample? SliderSampleFor((string PresetLabel, Gender Gender, int Weight) key)
        => PresetModelLookup.TryGetValue((key.PresetLabel, key.Gender), out var preset)
            ? SliderSample.For(preset, key.Weight)
            : null;
}

public partial class VM_BodyTypeProfile : VM, GongSolutions.Wpf.DragDrop.IDropTarget
{
    private readonly BodyTypeProfile _source;

    // Kept so Dispose can unsubscribe: the editor (and its AvailableDescriptors) outlives every
    // profile, so a handler left attached keeps each reloaded or replaced profile in memory.
    private System.Collections.Specialized.NotifyCollectionChangedEventHandler? _availableDescriptorsChanged;

    /// <summary>Unsubscribes from the editor's descriptor list, then disposes this profile's subscriptions.</summary>
    public override void Dispose()
    {
        if (_availableDescriptorsChanged != null)
        {
            _parent.AvailableDescriptors.CollectionChanged -= _availableDescriptorsChanged;
            _availableDescriptorsChanged = null;
        }
        base.Dispose();
    }

    /// <summary>Hidden reference points of the body this profile is scanned on; no UI binds to these.</summary>
    internal List<BaseMeshAnchor> BaseMeshAnchors { get; set; } = new();
    private readonly VM_BodyTypeProfileEditor _parent;

    public VM_BodyTypeProfile(BodyTypeProfile source, VM_BodyTypeProfileEditor parent)
    {
        _source = source ?? new BodyTypeProfile();
        _parent = parent;

        Id = _source.Id;
        Name = _source.Name ?? "";
        BodyTypeName = _source.BodyTypeName ?? "";
        BaseMeshAnchors = _source.BaseMeshAnchors?.Where(a => a != null).ToList() ?? new List<BaseMeshAnchor>();

        FingerprintVertexCount = _source.Fingerprint?.VertexCount ?? 0;
        FingerprintShapeCounts = _source.Fingerprint?.ShapeVertexCounts != null
            ? string.Join(", ", _source.Fingerprint.ShapeVertexCounts.Select(kv => kv.Key + ":" + kv.Value))
            : "";

        if (_source.KeyVertices != null)
        {
            foreach (var k in _source.KeyVertices)
            {
                if (k == null) continue;
                KeyVertices.Add(new VM_NamedKeyVertex(k, this));
            }
        }
        if (_source.Regions != null)
        {
            foreach (var r in _source.Regions)
            {
                if (r == null) continue;
                var rvm = new VM_NamedRegion(r, this);
                Regions.Add(rvm);
                _regionLastNames[rvm] = rvm.Name ?? "";
            }
        }
        RecomputeDuplicateRegionNames();
        if (_source.Measurements != null)
        {
            foreach (var m in _source.Measurements)
            {
                if (m == null) continue;
                Measurements.Add(new VM_MeasurementDefinition(m, this));
            }
        }
        if (_source.Rules != null)
        {
            foreach (var r in _source.Rules)
            {
                if (r == null) continue;
                Rules.Add(new VM_MeasurementRule(r, this));
            }
        }
        if (_source.DefaultDescriptorValuesByCategory != null)
        {
            foreach (var kv in _source.DefaultDescriptorValuesByCategory)
            {
                if (string.IsNullOrEmpty(kv.Key) || string.IsNullOrEmpty(kv.Value)) continue;
                _defaultValueByCategory[kv.Key] = kv.Value;
            }
        }
        if (_source.PresetAnnotations != null)
        {
            foreach (var pa in _source.PresetAnnotations)
            {
                if (pa == null) continue;
                PresetAnnotations.Add(pa);
            }
        }
        AnnotatorPrefs = _source.AnnotatorPrefs ?? new AnnotatorPreferences();

        AddMeasurement = new RelayCommand(
            canExecute: _ => true,
            execute: _ => Measurements.Add(new VM_MeasurementDefinition(new MeasurementDefinition { Name = NextDefaultName("Measurement", Measurements.Select(x => x.Name)) }, this)));

        UndoRegionEditCommand = new RelayCommand(
            canExecute: _ => CanUndoRegionEdit,
            execute: _ => UndoRegionEdit());
        RedoRegionEditCommand = new RelayCommand(
            canExecute: _ => CanRedoRegionEdit,
            execute: _ => RedoRegionEdit());

        // Developer convenience: uniform Ctrl+S/Ctrl+L on every Body Type Profile sub-tab
        // (KeyVertices, Measurements, Rules) saves and loads that tab's collection as a
        // standalone JSON envelope. Format matches the Revised_BodyTypeProfile_Rules.json
        // reference style — top-level { "IsPatch": ..., "<CollectionName>": [...] } with
        // documentation __comment_* siblings tolerated on load (Newtonsoft ignores unknown
        // properties).
        //
        // Load auto-detects the mode from the IsPatch flag: false / absent → wholesale-replace
        // with a YesNo confirmation when the target collection is non-empty (legacy behavior;
        // identical for files written before the flag existed); true → add-or-replace by Name
        // (KeyVertices / Measurements) or by Id (Rules) via the Apply*Patch helpers, with a
        // distinct "Apply patch?" confirmation. Rules patches additionally honor RulesToDelete
        // (delete-then-add ordering avoids visual flicker).
        //
        // Save is multi-shortcut: Ctrl+S writes a full snapshot (IsPatch=false); patch saves
        // use Ctrl+Shift+P (Measurements: selected rows; Rules: rules under the selected tree
        // node); Rules also has Ctrl+Shift+Alt+P which opens a picker window for marking
        // additional deletions. KeyVertices Ctrl+S is smart: 0 / all rows selected → full
        // snapshot, strict subset selected → patch.
        SaveKeyVerticesToJson = new RelayCommand(
            canExecute: _ => KeyVertices.Count > 0,
            execute: _ => SaveKeyVerticesToJsonFile());
        LoadKeyVerticesFromJson = new RelayCommand(
            canExecute: _ => true,
            execute: _ => LoadKeyVerticesFromJsonFile());
        SaveMeasurementsToJson = new RelayCommand(
            canExecute: _ => Measurements.Count > 0,
            execute: _ => SaveMeasurementsToJsonFile());
        SaveMeasurementsPatchToJson = new RelayCommand(
            canExecute: _ => Measurements.Count > 0,
            execute: _ => SaveMeasurementsPatchToJsonFile());
        LoadMeasurementsFromJson = new RelayCommand(
            canExecute: _ => true,
            execute: _ => LoadMeasurementsFromJsonFile());
        SaveRulesToJson = new RelayCommand(
            canExecute: _ => Rules.Count > 0,
            execute: _ => SaveRulesToJsonFile());
        SaveRulesPatchToJson = new RelayCommand(
            canExecute: _ => Rules.Count > 0,
            execute: _ => SaveRulesPatchToJsonFile());
        SaveRulesPatchWithDeletesToJson = new RelayCommand(
            canExecute: _ => Rules.Count > 0,
            execute: _ => SaveRulesPatchWithDeletesToJsonFile());
        LoadRulesFromJson = new RelayCommand(
            canExecute: _ => true,
            execute: _ => LoadRulesFromJsonFile());

        // Measurements tab also has secondary export shortcuts that pre-date the uniform
        // JSON contract — Ctrl+Shift+S writes a CSV for spreadsheet analysis (includes
        // the LiveValue column resolved against the loaded mesh), Ctrl+C copies the same
        // table as TSV onto the clipboard for direct Excel/Sheets paste. Both are
        // one-way developer conveniences — round-trip authoring uses the JSON path.
        SaveMeasurementsToCsv = new RelayCommand(
            canExecute: _ => Measurements.Count > 0,
            execute: _ => SaveMeasurementsToCsvFile());
        CopyMeasurementsToClipboard = new RelayCommand(
            canExecute: _ => Measurements.Count > 0,
            execute: _ => CopyMeasurementsToClipboardTsv());

        // Ctrl+Alt+Shift+S on the Measurements tab: drives a scan across every (preset,
        // weight) target for this profile and dumps the resulting measurement table as a
        // single cumulative CSV. Skips the scan when the cache is already fresh + complete.
        // Fire-and-forget — the async helper awaits the scan internally.
        SaveAllMeasurementsToCsv = new RelayCommand(
            canExecute: _ => Measurements.Count > 0 && !_parent.IsScanning,
            execute: _ => _ = SaveAllMeasurementsToCsvAsync());

        // Ctrl+Shift+H on the Measurements tab: bulk-export one histogram CSV per
        // measurement into a user-chosen folder. Drives a scan first if the cache is
        // stale or empty (matches the per-row H button's behavior). Uses the persisted
        // bin count when "Persist" is on, else the histogram default — so a Ctrl+Shift+H
        // produces the same binning the user would see when opening individual H windows.
        SaveAllMeasurementHistogramsToCsv = new RelayCommand(
            canExecute: _ => Measurements.Count > 0 && !_parent.IsScanning,
            execute: _ => _ = SaveAllMeasurementHistogramsToCsvAsync());

        // Ctrl+Alt+Shift+S on the Match Presets tab: dumps the current ScanResults as a
        // long-format CSV (one row per matched descriptor per preset/weight). Drives a
        // scan first if the cache is stale or empty so the export reflects today's rules.
        SaveDescriptorMatchesToCsv = new RelayCommand(
            canExecute: _ => Rules.Count > 0 && !_parent.IsScanning,
            execute: _ => _ = SaveDescriptorMatchesToCsvAsync());

        AddRule = new RelayCommand(
            canExecute: _ => true,
            execute: _ =>
            {
                var rule = new MeasurementRule { Descriptor = new BodyShapeDescriptor.LabelSignature() };
                // Pre-fill Descriptor (Category, Value) from the current tree selection so adding
                // a rule from a focused value node lands the new rule under that branch instead
                // of forcing the user to pick the Category + Value again. Category-level
                // selection only pre-fills the Category; Value stays blank until the user picks
                // one in the new rule's editor. No selection → fully blank rule (old behavior).
                if (SelectedRuleTreeNode is VM_RuleTreeValueNode valNode)
                {
                    rule.Descriptor.Category = valNode.Category;
                    rule.Descriptor.Value = valNode.Value;
                }
                else if (SelectedRuleTreeNode is VM_RuleTreeCategoryNode catNode)
                {
                    rule.Descriptor.Category = catNode.Category;
                }
                rule.GroupsORlogic.Add(new AndGatedMeasurementGroup());
                var vmRule = new VM_MeasurementRule(rule, this);
                Rules.Add(vmRule);
                // RebuildRuleTree + RefreshFilteredRules already fire from the Rules
                // CollectionChanged hook wired in the ctor, so vmRule appears in FilteredRules
                // automatically when its descriptor matches the current selection.
            });

        AddDescriptorCommand = new RelayCommand(
            canExecute: _ => CanAddDescriptor(),
            execute: _ => AddDescriptorFromInputs());

        DeleteSelectedTreeNodeCommand = new RelayCommand(
            canExecute: _ => CanDeleteSelectedTreeNode(),
            execute: _ => DeleteSelectedTreeNode());

        CaptureFingerprintFromActiveViewer = new RelayCommand(
            canExecute: _ => ActiveViewer != null,
            execute: _ =>
            {
                if (ActiveViewer == null) return;
                var counts = ActiveViewer.GetCurrentShapeVertexCounts();
                FingerprintVertexCount = counts.Values.Sum();
                FingerprintShapeCounts = string.Join(", ", counts.Select(kv => kv.Key + ":" + kv.Value));
                AutoRemapKeyVertexShapeNames(counts);
                RefreshMeasurementValues();
            });

        RemoveSelectedKeyVertex = new RelayCommand(
            canExecute: _ => SelectedKeyVertex != null,
            execute: _ =>
            {
                var k = SelectedKeyVertex;
                if (k == null) return;
                KeyVertices.Remove(k);
            });

        // Creates a Region-strategy key vertex referencing the first available region. A Region KV
        // scans that region's member vertices instead of an authored AABB, so it needs at least one
        // region to point at — when none exist we surface a notification instead of adding a row that
        // could never resolve. The user renames the row and picks the intended region/criterion after.
        AddKeyVertexFromRegion = new RelayCommand(
            canExecute: _ => true,
            execute: _ =>
            {
                var firstRegion = Regions.FirstOrDefault(r => !string.IsNullOrEmpty(r.Name));
                if (firstRegion == null)
                {
                    MessageWindow.DisplayNotificationOK(
                        "No Regions Available",
                        "A Region-strategy key vertex can't be created until one or more Regions exist. " +
                        "Create a Region on the Regions tab first, then try again.");
                    return;
                }

                var model = new NamedKeyVertex
                {
                    Name = NextDefaultName("KV", KeyVertices.Select(k => k.Name)),
                    ShapeName = firstRegion.ShapeName ?? "",
                    Strategy = KeyVertexStrategy.Region,
                    RegionRefName = firstRegion.Name,
                };
                var vm = new VM_NamedKeyVertex(model, this);
                KeyVertices.Add(vm);
                SelectedKeyVertex = vm;
                RefreshMeasurementValues();
            });

        ShowPicksInViewer = new RelayCommand(
            canExecute: _ => ActiveViewer != null && KeyVertices.Count > 0,
            execute: _ =>
            {
                if (ActiveViewer == null) return;
                var entries = KeyVertices
                    .Where(k => !string.IsNullOrEmpty(k.ShapeName) && k.VertexIndex >= 0)
                    .Select(k => (k.ShapeName, k.VertexIndex));
                ActiveViewer.BodyShape().ShowKeyVerticesInViewer(entries);
            });

        // Explicit one-shot import that bypasses the CapturePicks toggle: takes whatever pick
        // rows are currently highlighted in the viewer's pick-info list and appends them as
        // KeyVertex rows, skipping any (shape, index) already present so re-clicking the
        // button is a safe no-op. Lets the user pick freely in the viewer, then promote only
        // the interesting ones instead of having every click flow into the roster.
        CaptureSelectedPicks = new RelayCommand(
            canExecute: _ => ActiveViewer != null && ActiveViewer.BodyShape().SelectedPicks.Count > 0,
            execute: _ =>
            {
                var viewer = ActiveViewer;
                if (viewer == null) return;
                VM_NamedKeyVertex? firstAdded = null;
                foreach (var row in viewer.BodyShape().SelectedPicks)
                {
                    if (row == null) continue;
                    var shapeName = row.ShapeName ?? "";
                    if (string.IsNullOrEmpty(shapeName) || row.VertexIndex < 0) continue;
                    bool duplicate = KeyVertices.Any(k =>
                        k.VertexIndex == row.VertexIndex
                        && string.Equals(k.ShapeName ?? "", shapeName, StringComparison.OrdinalIgnoreCase));
                    if (duplicate) continue;
                    var model = new NamedKeyVertex
                    {
                        Name = NextDefaultName("KV", KeyVertices.Select(k => k.Name)),
                        ShapeName = shapeName,
                        VertexIndex = row.VertexIndex,
                    };
                    var vm = new VM_NamedKeyVertex(model, this);
                    KeyVertices.Add(vm);
                    firstAdded ??= vm;
                }
                if (firstAdded != null)
                {
                    SelectedKeyVertex = firstAdded;
                    RefreshMeasurementValues();
                }
            });

        // Re-evaluate live values whenever the measurement collection changes shape or
        // any row's definition fields (Kind / Axis / VertexRefA..D) are edited in the grid.
        foreach (var m in Measurements) m.PropertyChanged += OnMeasurementRowPropertyChanged;
        Measurements.CollectionChanged += (_, args) =>
        {
            if (args.OldItems != null)
                foreach (VM_MeasurementDefinition m in args.OldItems)
                {
                    m.PropertyChanged -= OnMeasurementRowPropertyChanged;
                    _measurementLastNames.Remove(m);
                }
            if (args.NewItems != null)
                foreach (VM_MeasurementDefinition m in args.NewItems)
                {
                    m.PropertyChanged += OnMeasurementRowPropertyChanged;
                    _measurementLastNames[m] = m.Name ?? "";
                }
            RefreshMeasurementValues();
            RecomputeDuplicateMeasurementNames();
            // Adding a Measurement can fix a previously-invalid condition reference;
            // removing one can break previously-valid ones. Re-derive both ways.
            RecomputeConditionRefValidity();
            // ...and the same for MeasurementRatio operands, whose pickers list the other rows.
            NotifyAvailableMeasurementNamesChanged();
            RecomputeMeasurementRefValidity();
        };

        // Re-evaluate when the key-vertex roster changes (a measurement may reference a
        // newly-added vertex name, or lose a deleted one).
        KeyVertices.CollectionChanged += (_, __) =>
        {
            RefreshMeasurementValues();
            // Same dual-direction logic as Measurements above: deleting a referenced KV
            // breaks the measurements that pointed at it, adding one can fix stale refs.
            RecomputeMeasurementRefValidity();
        };

        // Mirror the Measurement hookup for KeyVertices so per-row Name edits drive the
        // duplicate-name highlight. Kept as its own subscription rather than folded into
        // the existing scan-invalidation block below so the duplicate logic is easy to
        // locate next to its companion Measurement subscription.
        foreach (var k in KeyVertices) k.PropertyChanged += OnKeyVertexRowPropertyChanged;
        KeyVertices.CollectionChanged += (_, args) =>
        {
            if (args.OldItems != null)
                foreach (VM_NamedKeyVertex k in args.OldItems)
                {
                    k.PropertyChanged -= OnKeyVertexRowPropertyChanged;
                    _kvLastNames.Remove(k);
                }
            if (args.NewItems != null)
                foreach (VM_NamedKeyVertex k in args.NewItems)
                {
                    k.PropertyChanged += OnKeyVertexRowPropertyChanged;
                    _kvLastNames[k] = k.Name ?? "";
                }
            RecomputeDuplicateKeyVertexNames();
        };

        // Regions roster: re-fingerprint + recompute duplicate names when rows are added/removed or
        // a row's box/name is edited. A region edit changes a RegionVolume measurement's fingerprint
        // the same way a key-vertex edit changes a distance measurement's, so the cache-staleness
        // revalidation must see region changes too.
        foreach (var r in Regions) r.PropertyChanged += OnRegionRowPropertyChanged;
        Regions.CollectionChanged += (_, args) =>
        {
            if (args.OldItems != null)
                foreach (VM_NamedRegion r in args.OldItems)
                {
                    r.PropertyChanged -= OnRegionRowPropertyChanged;
                    _regionLastNames.Remove(r);
                    InvalidateResolvedRegion((r.Name ?? "").Trim()); // drop a deleted region's baked cache
                }
            if (args.NewItems != null)
                foreach (VM_NamedRegion r in args.NewItems)
                {
                    r.PropertyChanged += OnRegionRowPropertyChanged;
                    _regionLastNames[r] = r.Name ?? "";
                }
            RecomputeDuplicateRegionNames();
            NotifyAvailableRegionNamesChanged(); // a region added/removed changes the dropdown lists
            RevalidateMeasurementCacheStale();
            RefreshMeasurementValues();
        };

        // Scan cache invalidation. Two distinct staleness signals:
        //   * MeasurementCache stale — KeyVertices or MeasurementDefinitions changed, so the
        //     cached numbers themselves are wrong. Requires a real re-scan (mesh deformation
        //     + Evaluate). Implies ScanResults stale too.
        //   * ScanResults stale (only) — Rules changed but the underlying measurements are
        //     still valid. A "re-scan" is just rule re-evaluation against the cache, so it's
        //     instantaneous and could even auto-rebuild; today it still requires a Scan click,
        //     but that scan does no mesh work (every iteration is a cache hit).
        KeyVertices.CollectionChanged += (_, __) => RevalidateMeasurementCacheStale();
        foreach (var m in Measurements) m.PropertyChanged += OnMeasurementCacheInvalidatingChange;
        Measurements.CollectionChanged += (_, args) =>
        {
            if (args.OldItems != null)
                foreach (VM_MeasurementDefinition m in args.OldItems) m.PropertyChanged -= OnMeasurementCacheInvalidatingChange;
            if (args.NewItems != null)
                foreach (VM_MeasurementDefinition m in args.NewItems) m.PropertyChanged += OnMeasurementCacheInvalidatingChange;
            RevalidateMeasurementCacheStale();
        };
        foreach (var r in Rules) HookRuleForScanInvalidation(r);
        foreach (var r in Rules) HookRuleForTreeRebuild(r);
        Rules.CollectionChanged += (_, args) =>
        {
            if (args.OldItems != null)
            {
                foreach (VM_MeasurementRule r in args.OldItems)
                {
                    UnhookRuleForScanInvalidation(r);
                    UnhookRuleForTreeRebuild(r);
                }
            }
            if (args.NewItems != null)
            {
                foreach (VM_MeasurementRule r in args.NewItems)
                {
                    HookRuleForScanInvalidation(r);
                    HookRuleForTreeRebuild(r);
                }
            }
            RevalidateRulesStale();
            RebuildRuleTree();
            RefreshFilteredRules();
        };

        // The Rules tab tree is driven by AvailableDescriptors (TemplateDescriptors). Rebuild
        // when descriptors are added/removed (e.g. the user uses the Add-from-tree command
        // or edits TemplateDescriptors in OBody Misc Settings).
        _availableDescriptorsChanged = (_, __) =>
        {
            RebuildRuleTree();
            RefreshFilteredRules();
        };
        _parent.AvailableDescriptors.CollectionChanged += _availableDescriptorsChanged;

        // Initial tree build: ctor's Rules-add loop preceded the CollectionChanged hook, so
        // populate the tree now from whatever's in place. The tree is empty until this fires.
        RebuildRuleTree();
        RefreshFilteredRules();

        RefreshMeasurementValues();

        // First-paint duplicate-name detection. Profiles loaded from JSON (legacy or
        // hand-edited) may already contain colliding names; without this call the red
        // highlights and banner counts wouldn't appear until the user actually edited a row.
        RecomputeDuplicateKeyVertexNames();
        RecomputeDuplicateMeasurementNames();

        // Prime the per-row Name caches so the first user-driven rename produces a correct
        // (old, new) diff. Subsequent rows added via the grid get their entry in the
        // CollectionChanged handler above.
        foreach (var k in KeyVertices) _kvLastNames[k] = k.Name ?? "";
        foreach (var m in Measurements) _measurementLastNames[m] = m.Name ?? "";

        // First-paint ref-validity detection. Same rationale as the duplicate-name block:
        // a JSON-loaded profile may already reference a non-existent key vertex (deleted
        // in an earlier session) and the red wash needs to appear on first paint.
        RecomputeMeasurementRefValidity();
        RecomputeConditionRefValidity();

        // Ctrl+Z / Ctrl+Y on the Measurements tab: baseline the history now that the rows are loaded.
        InitMeasurementHistory();

        // Repaint the measurement-line overlay whenever the user picks a different
        // measurement. Using the raw PropertyChanged event keeps this file free of
        // additional ReactiveUI wiring (the profile's lifetime is bounded by the
        // containing editor, so we skip the IDisposable dance).
        PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(SelectedMeasurement))
            {
                // Measurement highlight is suppressed while the bulge debug overlay is on;
                // the toggle's off-handler restores it via the same RefreshMeasurementHighlight
                // call, so picking a different measurement while the overlay is active
                // simply queues the new highlight to appear after the next toggle-off.
                // Coalesced with the grid's SelectionChanged (UpdateSelectedMeasurements), which follows
                // this binding update for the same click: one overlay rebuild per click, not two.
                if (!ShowBulgeOverlay) ScheduleMeasurementHighlight();
            }
            else if (args.PropertyName == nameof(SelectedKeyVertex))
            {
                // When the user clicks a KeyVertex row, ask the viewer to select the
                // matching pick (if the user previously clicked "Show Picks in Viewer"
                // so the pick exists). The viewer will then turn that marker green.
                // Works for both strategies: Explicit uses the stored VertexIndex, and
                // BoundingBox uses the cached resolved index (see RefreshBoundingBoxMarkerPositions
                // and RuleMatches, which both write the resolution back to kv.VertexIndex).
                // No-ops silently when the pick isn't present in the current picks list.
                var kv = SelectedKeyVertex;
                if (kv != null
                    && ActiveViewer != null
                    && !string.IsNullOrEmpty(kv.ShapeName)
                    && kv.VertexIndex >= 0)
                {
                    ActiveViewer.BodyShape().RequestSelectPickByShapeAndIndex(kv.ShapeName, kv.VertexIndex);
                    // Transient "you-are-here" sphere for the selected row, drawn even when
                    // no matching Picks entry exists. Doesn't add a Picks row (so the picks
                    // ListBox stays uncluttered) and is cleared automatically when the user
                    // selects a different row, deselects, or switches profile.
                    ActiveViewer.BodyShape().SetPreviewKeyVertex(kv.ShapeName, kv.VertexIndex);
                }
                else
                {
                    // Deselection (or unresolved row): drop the preview so it doesn't linger
                    // on the model after the user clicks away from a row.
                    ActiveViewer?.BodyShape().SetPreviewKeyVertex(null, -1);
                }

                SyncPendingBoxEditSessionWithSelection(kv);
            }
            else if (args.PropertyName == nameof(SelectedRegion))
            {
                // Region row selected/deselected: bring up its box for editing (so the purple preview
                // markers + wireframe appear and the box can be adjusted) and repaint the overlay.
                SyncRegionBoxEditSessionWithSelection(SelectedRegion);
                RefreshRegionOverlay();

                // The selected row defines which box the bulge debug overlay targets when
                // no pending-box edit is active, so refresh when switching rows.
                if (ShowBulgeOverlay) RefreshBulgeOverlay();
            }
            else if (args.PropertyName == nameof(ShowBulgeOverlay))
            {
                if (ShowBulgeOverlay)
                {
                    RefreshBulgeOverlay();
                }
                else
                {
                    // Restore whatever measurement highlight was selected before the overlay
                    // took over the line channel. SetMeasurementLines(null) inside the
                    // refresh covers the no-selection case.
                    RefreshMeasurementHighlight();
                }
            }
        };
    }

    private void OnMeasurementRowPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Only the definition fields matter. Everything else a row raises is derived: LiveValue (the
        // result of recomputation -- re-running on it would loop), the duplicate / ref-validity flags
        // (written by the recompute methods themselves), the cross-row pick lists (raised on EVERY row
        // whenever a measurement / region is added, removed or renamed) and Fody's dependent UI flags
        // (ShowAxisField etc., raised alongside each Kind change). Reacting to those re-evaluated the
        // whole profile once per row per notification -- dozens of full refreshes per edit.
        if (e.PropertyName == null || !MeasurementDefinitionProperties.Contains(e.PropertyName)) return;
        RefreshMeasurementValues();
        if (e.PropertyName == nameof(VM_MeasurementDefinition.Name)
            && sender is VM_MeasurementDefinition mr)
        {
            // Cascade rename into MeasurementCondition.MeasurementName before recomputing
            // condition validity. Without the cascade, otherwise-valid conditions would
            // briefly flash red between the Name commit and a manual re-edit.
            if (_measurementLastNames.TryGetValue(mr, out var oldName))
            {
                CascadeMeasurementRename(oldName, mr.Name ?? "");
            }
            _measurementLastNames[mr] = mr.Name ?? "";
            RecomputeDuplicateMeasurementNames();
            RecomputeConditionRefValidity();
            NotifyAvailableMeasurementNamesChanged();
            RecomputeMeasurementRefValidity();
        }
        // Which measurements are evaluated depends on Enabled plus the ratio operand graph (an enabled
        // ratio keeps its operands active), so re-flag conditions that read a disabled measurement.
        if (e.PropertyName == nameof(VM_MeasurementDefinition.Enabled)
            || e.PropertyName == nameof(VM_MeasurementDefinition.Kind)
            || e.PropertyName == nameof(VM_MeasurementDefinition.MeasurementRefA)
            || e.PropertyName == nameof(VM_MeasurementDefinition.MeasurementRefB))
        {
            RecomputeConditionRefValidity();
        }
        // User-driven edits to a vertex-ref field (or to Kind, which gates whether C/D
        // matter) can leave the row in an invalid state — re-derive the row's flags.
        if (e.PropertyName == nameof(VM_MeasurementDefinition.VertexRefA)
            || e.PropertyName == nameof(VM_MeasurementDefinition.VertexRefB)
            || e.PropertyName == nameof(VM_MeasurementDefinition.VertexRefC)
            || e.PropertyName == nameof(VM_MeasurementDefinition.VertexRefD)
            || e.PropertyName == nameof(VM_MeasurementDefinition.MeasurementRefA)
            || e.PropertyName == nameof(VM_MeasurementDefinition.MeasurementRefB)
            || e.PropertyName == nameof(VM_MeasurementDefinition.Kind))
        {
            RecomputeMeasurementRefValidity();
        }
    }

    /// <summary>Per-row PropertyChanged handler for the KeyVertices grid that drives the
    /// duplicate-name highlight, the rename cascade into Measurements, and the
    /// downstream measurement-ref validity flags. Mirror of
    /// <see cref="OnMeasurementRowPropertyChanged"/>; kept separate so each grid's
    /// invalidation rules stay readable.</summary>
    private void OnKeyVertexRowPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(VM_NamedKeyVertex.HasDuplicateName)) return;
        if (e.PropertyName == nameof(VM_NamedKeyVertex.ResolutionState)) return;
        if (e.PropertyName == nameof(VM_NamedKeyVertex.Name)
            && sender is VM_NamedKeyVertex kv)
        {
            // Cascade rename into Measurement.VertexRefA/B/C/D so existing references
            // survive the rename. Done before the validity recompute so cascaded
            // references stay marked valid without flickering.
            if (_kvLastNames.TryGetValue(kv, out var oldName))
            {
                CascadeKeyVertexRename(oldName, kv.Name ?? "");
            }
            _kvLastNames[kv] = kv.Name ?? "";
            RecomputeDuplicateKeyVertexNames();
            RecomputeMeasurementRefValidity();
        }
        // User-initiated edit to VertexIndex (manual cell edit) or Strategy switch (Explicit
        // -> BoundingBox) implicitly resolves the post-Capture "this index is stale on the new
        // topology" warning, so clear the flag and refresh the resolution badges immediately
        // (otherwise the banner would linger until the next preset change). The auto-remap path
        // sets ShapeName before NeedsRepick, so it's already false when the ShapeName edit fires
        // there — only manual edits land here with NeedsRepick still true.
        if ((e.PropertyName == nameof(VM_NamedKeyVertex.VertexIndex)
                || e.PropertyName == nameof(VM_NamedKeyVertex.Strategy)
                || e.PropertyName == nameof(VM_NamedKeyVertex.ShapeName))
            && sender is VM_NamedKeyVertex repickRow
            && repickRow.NeedsRepick)
        {
            repickRow.NeedsRepick = false;
            RecomputeKeyVertexResolutionStates();
        }

        // Convert-on-strategy-change: promoting a row to Coordinate captures its zeroed-space anchor from
        // the current resolved vertex, so an Explicit/BoundingBox row can become an index-agnostic point in
        // place. Only fills an unset (all-zero) anchor, so re-touching the dropdown never clobbers a captured
        // one; a fresh pick — or a later marker refresh once a viewer is attached — fills it otherwise.
        if (e.PropertyName == nameof(VM_NamedKeyVertex.Strategy)
            && sender is VM_NamedKeyVertex coordRow
            && coordRow.Strategy == KeyVertexStrategy.Coordinate
            && coordRow.CoordX == 0f && coordRow.CoordY == 0f && coordRow.CoordZ == 0f
            && ActiveViewer != null
            && TryCaptureZeroedCoord(ActiveViewer, coordRow.ShapeName, coordRow.VertexIndex, out var ccx, out var ccy, out var ccz))
        {
            coordRow.CoordX = ccx; coordRow.CoordY = ccy; coordRow.CoordZ = ccz;
        }

        // Invalidate the measurement cache when a field that defines which vertex this KV resolves
        // to changes — i.e. the fields the fingerprint uses (MeasurementCacheStore.AppendKeyVertex):
        // ShapeName, Strategy, Criterion, and the box coords. Without this, editing a bounding box
        // left the cache looking valid and the Match Presets tab never prompted a re-scan.
        // VertexIndex only counts for Explicit rows; for BoundingBox it is re-resolved on every
        // preview by RefreshBoundingBoxMarkers, so invalidating on it would falsely flag the cache
        // stale each time a preset loads. Name is excluded: the rename cascade above keeps the
        // measurement references intact, so the computed values don't change.
        switch (e.PropertyName)
        {
            case nameof(VM_NamedKeyVertex.ShapeName):
            case nameof(VM_NamedKeyVertex.Strategy):
            case nameof(VM_NamedKeyVertex.Criterion):
            case nameof(VM_NamedKeyVertex.RegionRefName):
            case nameof(VM_NamedKeyVertex.BoxMinX):
            case nameof(VM_NamedKeyVertex.BoxMinY):
            case nameof(VM_NamedKeyVertex.BoxMinZ):
            case nameof(VM_NamedKeyVertex.BoxMaxX):
            case nameof(VM_NamedKeyVertex.BoxMaxY):
            case nameof(VM_NamedKeyVertex.BoxMaxZ):
            // Coordinate anchor coords are part of the fingerprint (AppendKeyVertex), so editing them
            // must invalidate the cache exactly like the box coords do.
            case nameof(VM_NamedKeyVertex.CoordX):
            case nameof(VM_NamedKeyVertex.CoordY):
            case nameof(VM_NamedKeyVertex.CoordZ):
                RevalidateMeasurementCacheStale();
                break;
            case nameof(VM_NamedKeyVertex.VertexIndex):
                if (sender is VM_NamedKeyVertex vkv && vkv.Strategy == KeyVertexStrategy.Explicit)
                    RevalidateMeasurementCacheStale();
                break;
        }
    }

    /// <summary>Last-seen Name per region row, for rename-cascade detection (mirrors
    /// <see cref="_kvLastNames"/>). Seeded on add; updated on every Name change.</summary>
    private readonly Dictionary<VM_NamedRegion, string> _regionLastNames = new();

    /// <summary>Region analog of <see cref="OnKeyVertexRowPropertyChanged"/>: drives duplicate-name
    /// highlighting, cascades a region rename into <see cref="MeasurementDefinition.RegionRefName"/>
    /// on any RegionVolume measurement that referenced the old name, invalidates the measurement
    /// cache when a box/shape field changes (the fields <see cref="MeasurementCacheStore.AppendRegion"/>
    /// hashes), and repaints the overlay when the selected region's box is edited. Skips the
    /// diagnostic/transient properties the row never persists.</summary>
    private void OnRegionRowPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(VM_NamedRegion.HasDuplicateName)) return;
        if (e.PropertyName == nameof(VM_NamedRegion.ResolutionState)) return;
        if (e.PropertyName == nameof(VM_NamedRegion.ResolveDiagnostic)) return;

        if (e.PropertyName == nameof(VM_NamedRegion.Name) && sender is VM_NamedRegion rRow)
        {
            if (_regionLastNames.TryGetValue(rRow, out var oldName))
            {
                CascadeRegionRename(oldName, rRow.Name ?? "");
                // Move the baked-region cache entry to the new key so a rename doesn't force a
                // re-resolve (the box/shape are unchanged, only the name).
                if (!string.IsNullOrEmpty(oldName) && _resolvedRegionCache.Remove(oldName, out var cached))
                {
                    var newName = (rRow.Name ?? "").Trim();
                    if (newName.Length > 0) _resolvedRegionCache[newName] = cached;
                }
            }
            _regionLastNames[rRow] = rRow.Name ?? "";
            RecomputeDuplicateRegionNames();
            NotifyAvailableRegionNamesChanged(); // a region rename changes the dropdown lists
        }

        switch (e.PropertyName)
        {
            case nameof(VM_NamedRegion.ShapeName):
            case nameof(VM_NamedRegion.BoxMinX):
            case nameof(VM_NamedRegion.BoxMinY):
            case nameof(VM_NamedRegion.BoxMinZ):
            case nameof(VM_NamedRegion.BoxMaxX):
            case nameof(VM_NamedRegion.BoxMaxY):
            case nameof(VM_NamedRegion.BoxMaxZ):
            case nameof(VM_NamedRegion.RotX):
            case nameof(VM_NamedRegion.RotY):
            case nameof(VM_NamedRegion.RotZ):
            case nameof(VM_NamedRegion.ExpectedCapCount):
            case nameof(VM_NamedRegion.CapMode):
                // The box/shape/rotation/cap/mode changed, so the baked resolution is stale — drop it
                // so the next GetOrResolveRegion re-bakes against the zeroed mesh. (GetOrResolveRegion
                // also re-resolves on a fingerprint mismatch, but invalidating here keeps it explicit.)
                if (sender is VM_NamedRegion edited) InvalidateResolvedRegion((edited.Name ?? "").Trim());
                RevalidateMeasurementCacheStale();
                // Re-resolve + repaint so the Status badge and overlay track the edited box live.
                RecomputeRegionResolutionStates();
                if (ReferenceEquals(sender, SelectedRegion)) RefreshRegionOverlay();
                break;
        }
    }

    /// <summary>Rewrites <see cref="MeasurementDefinition.RegionRefName"/> on every RegionVolume
    /// measurement, and <see cref="VM_NamedKeyVertex.RegionRefName"/> on every Region-strategy key
    /// vertex, that pointed at <paramref name="oldName"/> so a region rename doesn't orphan its
    /// references. Mirrors <see cref="CascadeKeyVertexRename"/>.</summary>
    private void CascadeRegionRename(string oldName, string newName)
    {
        var from = (oldName ?? "").Trim();
        var to = (newName ?? "").Trim();
        if (from.Length == 0 || to.Length == 0 || string.Equals(from, to, StringComparison.Ordinal)) return;
        foreach (var m in Measurements)
        {
            if (m != null && MeasurementMath.ReadsRegion(m.Kind)
                && string.Equals((m.RegionRefName ?? "").Trim(), from, StringComparison.Ordinal))
            {
                m.RegionRefName = to;
            }
        }
        foreach (var k in KeyVertices)
        {
            if (k != null && k.Strategy == KeyVertexStrategy.Region
                && string.Equals((k.RegionRefName ?? "").Trim(), from, StringComparison.Ordinal))
            {
                k.RegionRefName = to;
            }
        }
    }

    /// <summary>Set of trimmed names that appear on more than one row in <see cref="KeyVertices"/>.
    /// Authoritative source of truth for each row's <see cref="VM_NamedKeyVertex.HasDuplicateName"/>;
    /// rows never compute their own state.</summary>
    private readonly HashSet<string> _duplicateKeyVertexNames = new(StringComparer.Ordinal);
    private readonly HashSet<string> _duplicateMeasurementNames = new(StringComparer.Ordinal);

    /// <summary>Count of distinct duplicate names in <see cref="KeyVertices"/> (each shared
    /// name counted once, not per row). Drives the text of the warning banner above the
    /// KeyVertices grid; banner visibility uses <see cref="HasDuplicateKeyVertexNames"/>
    /// instead because WPF's DataTrigger Value="0" comparison against a boxed int via
    /// int.Equals("0") always returns false, which would leave the banner visible even at
    /// zero. The bool variant goes through the standard BoolToVisibilityConverter and
    /// behaves correctly.</summary>
    public int DuplicateKeyVertexCount { get; set; }
    public int DuplicateMeasurementCount { get; set; }
    public bool HasDuplicateKeyVertexNames { get; set; }
    public bool HasDuplicateMeasurementNames { get; set; }

    /// <summary>Recomputes <see cref="_duplicateKeyVertexNames"/> + <see cref="DuplicateKeyVertexCount"/>
    /// and pushes <see cref="VM_NamedKeyVertex.HasDuplicateName"/> onto every row. Called from
    /// the KeyVertices CollectionChanged handler, the per-row Name change handler, and once at
    /// the end of the ctor. O(n) where n is row count — negligible at typical profile sizes.</summary>
    private void RecomputeDuplicateKeyVertexNames()
    {
        // Trim + Ordinal match the downstream dictionary builders at RefreshMeasurementValues
        // and BodySlideMeasurementEvaluator. Empty names are skipped — an empty Name is already
        // filtered out of the lookup dictionary (AvailableKeyVertexNames), so collisions on ""
        // aren't user-facing ambiguity.
        _duplicateKeyVertexNames.Clear();
        foreach (var grp in KeyVertices
            .Where(k => !string.IsNullOrWhiteSpace(k.Name))
            .GroupBy(k => (k.Name ?? "").Trim(), StringComparer.Ordinal))
        {
            if (grp.Skip(1).Any()) _duplicateKeyVertexNames.Add(grp.Key);
        }
        foreach (var kv in KeyVertices)
        {
            var key = (kv.Name ?? "").Trim();
            kv.HasDuplicateName = !string.IsNullOrEmpty(key) && _duplicateKeyVertexNames.Contains(key);
        }
        DuplicateKeyVertexCount = _duplicateKeyVertexNames.Count;
        HasDuplicateKeyVertexNames = _duplicateKeyVertexNames.Count > 0;
    }

    private void RecomputeDuplicateMeasurementNames()
    {
        _duplicateMeasurementNames.Clear();
        foreach (var grp in Measurements
            .Where(m => !string.IsNullOrWhiteSpace(m.Name))
            .GroupBy(m => (m.Name ?? "").Trim(), StringComparer.Ordinal))
        {
            if (grp.Skip(1).Any()) _duplicateMeasurementNames.Add(grp.Key);
        }
        foreach (var m in Measurements)
        {
            var key = (m.Name ?? "").Trim();
            m.HasDuplicateName = !string.IsNullOrEmpty(key) && _duplicateMeasurementNames.Contains(key);
        }
        DuplicateMeasurementCount = _duplicateMeasurementNames.Count;
        HasDuplicateMeasurementNames = _duplicateMeasurementNames.Count > 0;
    }

    // ─── Reference-name cascade + validity tracking ────────────────────────────────────
    //
    // When the user renames a KeyVertex, every Measurement that referenced its old name
    // through VertexRefA/B/C/D is rewritten to the new name so the logical link survives.
    // Symmetric for Measurement renames into MeasurementCondition.MeasurementName. When a
    // referenced row is *deleted*, the cascade can't preserve the link — instead we mark
    // the orphaned reference invalid so the editor paints it red.
    //
    // Cascade needs the OLD name. Fody's PropertyChanged raises after the value changed,
    // so we cache each row's last-known name in a dictionary and diff in the handler.

    /// <summary>Last-known Name per KeyVertex row. Diffed in <see cref="OnKeyVertexRowPropertyChanged"/>
    /// to derive the (old, new) pair Fody's PropertyChanged event doesn't expose. Primed at
    /// the end of the ctor with every loaded row's initial name so the first user-driven
    /// edit produces a correct diff rather than treating the seed name as "old".</summary>
    private readonly Dictionary<VM_NamedKeyVertex, string> _kvLastNames = new();
    private readonly Dictionary<VM_MeasurementDefinition, string> _measurementLastNames = new();

    /// <summary>Rewrites every <see cref="VM_MeasurementDefinition.VertexRefA"/>/B/C/D
    /// equal to <paramref name="oldName"/> (Ordinal) to <paramref name="newName"/>. Triggered
    /// from <see cref="OnKeyVertexRowPropertyChanged"/> when a KV's Name actually changes.
    /// No-ops when oldName is empty (initial value) or unchanged.</summary>
    private void CascadeKeyVertexRename(string oldName, string newName)
    {
        if (string.IsNullOrEmpty(oldName)) return;
        if (string.Equals(oldName, newName, StringComparison.Ordinal)) return;
        foreach (var m in Measurements)
        {
            if (string.Equals(m.VertexRefA, oldName, StringComparison.Ordinal)) m.VertexRefA = newName;
            if (string.Equals(m.VertexRefB, oldName, StringComparison.Ordinal)) m.VertexRefB = newName;
            if (string.Equals(m.VertexRefC, oldName, StringComparison.Ordinal)) m.VertexRefC = newName;
            if (string.Equals(m.VertexRefD, oldName, StringComparison.Ordinal)) m.VertexRefD = newName;
        }
    }

    /// <summary>Rewrites every <see cref="VM_MeasurementCondition.MeasurementName"/> equal
    /// to <paramref name="oldName"/> across all Rules → Groups → Conditions.</summary>
    private void CascadeMeasurementRename(string oldName, string newName)
    {
        if (string.IsNullOrEmpty(oldName)) return;
        if (string.Equals(oldName, newName, StringComparison.Ordinal)) return;
        foreach (var r in Rules)
        {
            if (r?.Groups == null) continue;
            foreach (var g in r.Groups)
            {
                if (g?.Conditions == null) continue;
                foreach (var c in g.Conditions)
                {
                    if (string.Equals(c.MeasurementName, oldName, StringComparison.Ordinal))
                        c.MeasurementName = newName;
                }
            }
        }
        RenameMeasurementInRatioOperands(oldName, newName);
    }

    /// <summary>Points every MeasurementRatio operand that named <paramref name="oldName"/> at
    /// <paramref name="newName"/>. Shared by both rename cascades (the grid-row handler and the row's own
    /// Name hook); idempotent, so running twice is harmless. The ratio's cache fingerprint folds in its
    /// operands by content, not name, so this doesn't invalidate its cached values.</summary>
    internal void RenameMeasurementInRatioOperands(string oldName, string newName)
    {
        if (string.IsNullOrWhiteSpace(oldName) || string.IsNullOrWhiteSpace(newName)) return;
        oldName = oldName.Trim(); newName = newName.Trim();
        if (string.Equals(oldName, newName, StringComparison.Ordinal)) return;
        foreach (var m in Measurements)
        {
            if (m.Kind != MeasurementKind.MeasurementRatio) continue;
            if (string.Equals(m.MeasurementRefA?.Trim(), oldName, StringComparison.Ordinal)) m.MeasurementRefA = newName;
            if (string.Equals(m.MeasurementRefB?.Trim(), oldName, StringComparison.Ordinal)) m.MeasurementRefB = newName;
        }
    }

    /// <summary>Re-pushes each measurement row's operand dropdown list (see
    /// <see cref="VM_MeasurementDefinition.AvailableMeasurementNames"/>).</summary>
    private void NotifyAvailableMeasurementNamesChanged()
    {
        foreach (var m in Measurements) m.NotifyAvailableMeasurementNamesChanged();
    }

    /// <summary>Pushes <see cref="VM_MeasurementDefinition.IsRefAValid"/>/B/C/D onto every
    /// row based on the current <see cref="AvailableKeyVertexNames"/>. Empty refs are
    /// considered valid (they're inert, not broken). C and D are also considered valid when
    /// the measurement's <see cref="VM_MeasurementDefinition.ShowRefC"/> / <see cref="VM_MeasurementDefinition.ShowRefD"/> is false —
    /// for non-Ratio kinds, stale C/D fields don't affect evaluation and the red wash there
    /// would be noise.</summary>
    private void RecomputeMeasurementRefValidity()
    {
        using var perf = UiPerfTrace.Measure("RecomputeMeasurementRefValidity");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var kv in KeyVertices)
        {
            var n = (kv.Name ?? "").Trim();
            if (!string.IsNullOrEmpty(n)) names.Add(n);
        }
        var measurementNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in Measurements)
        {
            var n = (m.Name ?? "").Trim();
            if (!string.IsNullOrEmpty(n)) measurementNames.Add(n);
        }
        foreach (var m in Measurements)
        {
            bool ratio = m.Kind == MeasurementKind.MeasurementRatio;
            m.IsRefAValid = ratio || RefIsValid(m.VertexRefA, names);
            m.IsRefBValid = ratio || RefIsValid(m.VertexRefB, names);
            m.IsRefCValid = !m.ShowRefC || RefIsValid(m.VertexRefC, names);
            m.IsRefDValid = !m.ShowRefD || RefIsValid(m.VertexRefD, names);
            // An operand must name another row: a ratio of itself can never resolve.
            var self = (m.Name ?? "").Trim();
            m.IsMeasRefAValid = !ratio || (RefIsValid(m.MeasurementRefA, measurementNames) && !string.Equals(m.MeasurementRefA?.Trim(), self, StringComparison.Ordinal));
            m.IsMeasRefBValid = !ratio || (RefIsValid(m.MeasurementRefB, measurementNames) && !string.Equals(m.MeasurementRefB?.Trim(), self, StringComparison.Ordinal));
        }
    }

    private static bool RefIsValid(string? r, HashSet<string> names)
    {
        var t = (r ?? "").Trim();
        return string.IsNullOrEmpty(t) || names.Contains(t);
    }

    /// <summary>Pushes <see cref="VM_MeasurementCondition.IsMeasurementRefValid"/> and
    /// <see cref="VM_MeasurementCondition.IsMeasurementRefDisabled"/> onto every condition across all
    /// Rules → Groups → Conditions based on the current <see cref="AvailableMeasurementNames"/> and
    /// which of them are cached (see <see cref="MeasurementMath.CachedMeasurementNames"/>): a condition can only
    /// read an enabled measurement. A disabled operand of an enabled ratio is computed for the ratio but never
    /// cached, so a rule reading it directly would have no value to test.</summary>
    private void RecomputeConditionRefValidity()
    {
        using var perf = UiPerfTrace.Measure("RecomputeConditionRefValidity");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in Measurements)
        {
            var n = (m.Name ?? "").Trim();
            if (!string.IsNullOrEmpty(n)) names.Add(n);
        }
        var active = MeasurementMath.CachedMeasurementNames(Measurements.Where(m => m != null).Select(m => m.DumpToModel()));
        foreach (var r in Rules)
        {
            if (r?.Groups == null) continue;
            foreach (var g in r.Groups)
            {
                if (g?.Conditions == null) continue;
                foreach (var c in g.Conditions)
                {
                    c.IsMeasurementRefValid = RefIsValid(c.MeasurementName, names);
                    var refName = (c.MeasurementName ?? "").Trim();
                    c.IsMeasurementRefDisabled = c.Kind == MeasurementConditionKind.Measurement
                        && names.Contains(refName) && !active.Contains(refName);
                }
            }
        }
    }

    public string Id { get; }
    public string Name { get; set; }
    public string BodyTypeName { get; set; }

    public int FingerprintVertexCount { get; set; }
    public string FingerprintShapeCounts { get; set; }

    public ObservableCollection<VM_NamedKeyVertex> KeyVertices { get; } = new();
    public ObservableCollection<VM_NamedRegion> Regions { get; } = new();
    public ObservableCollection<VM_MeasurementDefinition> Measurements { get; } = new();
    public ObservableCollection<VM_MeasurementRule> Rules { get; } = new();

    /// <summary>Per-Category default descriptor value (Category -> Value): the in-VM mirror of
    /// <see cref="BodyTypeProfile.DefaultDescriptorValuesByCategory"/>. Authored via the Rules-tab
    /// tree's per-value "Make Default" checkbox; at most one Value per Category (a Category key maps
    /// to a single Value). Tree nodes are transient (recreated by <see cref="RebuildRuleTree"/>) so
    /// they read/write this canonical map through <see cref="GetDefaultValueForCategory"/> /
    /// <see cref="SetDefaultValueForCategory"/> rather than holding their own state — the choice
    /// survives every tree rebuild. Loaded in the ctor and written back by <see cref="DumpToModel"/>.</summary>
    private readonly Dictionary<string, string> _defaultValueByCategory = new(StringComparer.Ordinal);

    /// <summary>Tree representation of the Rules tab. One <see cref="VM_RuleTreeCategoryNode"/>
    /// per distinct <c>Category</c> in <see cref="VM_BodyTypeProfileEditor.AvailableDescriptors"/>,
    /// each with one <see cref="VM_RuleTreeValueNode"/> per <c>Value</c>. Rebuilt by
    /// <see cref="RebuildRuleTree"/> whenever the descriptor catalog or the rule collection
    /// changes. The Rules tab XAML binds its TreeView to this collection; <see cref="SelectedRuleTreeNode"/>
    /// drives <see cref="FilteredRules"/> on the right pane.</summary>
    public ObservableCollection<VM_RuleTreeCategoryNode> RuleTreeCategories { get; } = new();

    /// <summary>Currently-selected node in the Rules tab tree (either
    /// <see cref="VM_RuleTreeCategoryNode"/> or <see cref="VM_RuleTreeValueNode"/>, or null
    /// when nothing is selected). Setting this triggers <see cref="RefreshFilteredRules"/>
    /// via Fody's auto-PropertyChanged.</summary>
    public object? SelectedRuleTreeNode { get; set; }

    /// <summary>Subset of <see cref="Rules"/> filtered by the current tree selection: only
    /// rules whose Descriptor (Category, Value) matches the selected node. A Category-level
    /// selection includes every value in that category; a Value-level selection narrows to
    /// just that pair; null selection shows no rules. The Rules tab right-pane ItemsControl
    /// binds here instead of the full Rules list, so the editor only renders relevant rules.</summary>
    public ObservableCollection<VM_MeasurementRule> FilteredRules { get; } = new();

    /// <summary>Presets currently matching the rules under <see cref="SelectedRuleTreeNode"/>.
    /// Populated from <see cref="ScanResults"/> + <see cref="MeasurementCache"/> by
    /// <see cref="RefreshSelectedNodeMatchingPresets"/>. One row per (preset, gender, weight)
    /// slice; each row also carries a formatted measurement-values string for every
    /// measurement referenced by any filtered rule, so the user can see the numbers that
    /// pushed the slice past the rule's thresholds inline.
    /// <para>Stays empty when <see cref="ScanResultsStale"/> is set or no scan cache exists —
    /// see <see cref="SelectedNodeMatchingStatus"/> for the user-facing reason.</para>
    /// <para>Rebuilt when the selected tree node changes, when the scan cache is auto-rebuilt
    /// after a rule edit, and when the scan stale flag flips.</para></summary>
    public ObservableCollection<VM_RuleNodeMatchRow> SelectedNodeMatchingPresets { get; } = new();

    /// <summary>Currently-selected row in <see cref="SelectedNodeMatchingPresets"/>. Setting
    /// triggers the editor's <see cref="VM_BodyTypeProfileEditor.OnRuleNodeMatchRowSelected"/>
    /// reaction (loads the slice in the viewer). Reset to null on every refresh so a stale
    /// selection from a different tree node can't sneak through.</summary>
    public VM_RuleNodeMatchRow? SelectedNodeMatchRow { get; set; }

    /// <summary>One-line status string shown above <see cref="SelectedNodeMatchingPresets"/>:
    /// row count when populated, an explanation when empty (no selection / stale cache / no
    /// scan / zero matches). Fody re-fires on assignment so the XAML TextBlock updates in
    /// place without an extra Converter.</summary>
    public string SelectedNodeMatchingStatus { get; set; } = "";

    /// <summary>Sentinel option for the matching-presets sort dropdown that selects the default
    /// (Gender, Preset, Weight) ordering. Kept as a constant so the VM and the "is this the name
    /// sort?" check can't drift.</summary>
    public const string RuleNodeSortByName = "Name";

    /// <summary>Options for the matching-presets list sort dropdown (Rules tab). Always starts
    /// with <see cref="RuleNodeSortByName"/>, followed by every available measurement name —
    /// the ones referenced by any rule under the displayed node listed first (so the metrics the
    /// rule actually keys on are easiest to reach), then the remaining measurements. Rebuilt by
    /// <see cref="RefreshRuleNodeSortOptions"/> on every list refresh.</summary>
    public ObservableCollection<string> RuleNodeSortOptions { get; } = new() { RuleNodeSortByName };

    /// <summary>Selected sort for <see cref="SelectedNodeMatchingPresets"/>. <see cref="RuleNodeSortByName"/>
    /// (default) keeps the (Gender, Preset, Weight) order; any other value is a measurement name,
    /// sorting rows by that measurement's cached value descending (slices missing the value sink to
    /// the bottom). Fody calls <see cref="OnSelectedRuleNodeSortOptionChanged"/> on change.</summary>
    public string SelectedRuleNodeSortOption { get; set; } = RuleNodeSortByName;

    /// <summary>Set while <see cref="RefreshRuleNodeSortOptions"/> repairs an invalid selection,
    /// so the resulting <see cref="SelectedRuleNodeSortOption"/> write doesn't trigger a resort of
    /// the not-yet-populated list (the caller populates with the correct sort itself).</summary>
    private bool _suppressRuleNodeResort;

    /// <summary>Fody-invoked reaction to a sort-dropdown change: re-orders the already-built rows
    /// in place (no match recomputation needed).</summary>
    private void OnSelectedRuleNodeSortOptionChanged()
    {
        if (_suppressRuleNodeResort) return;
        ResortMatchingPresets();
    }

    /// <summary>"Show Measurements" toggle for the Rules tab, mirroring the Match Presets one. When
    /// on, every measurement referenced by the rule(s) currently in view (the rules under the
    /// selected tree node, or the rule being temp-edited) is drawn in the viewer's measurement-line
    /// overlay. Unchecking restores the Measurements-grid fallback. Refreshed by this toggle and by
    /// every matching-presets refresh (node change / live edit) while it's on.</summary>
    public bool ShowRuleNodeMeasurements { get; set; }

    /// <summary>Fody-invoked reaction to the Show Measurements toggle.</summary>
    private void OnShowRuleNodeMeasurementsChanged() => RefreshRuleNodeMeasurementOverlay();

    /// <summary>"Show Closest Assignment" toggle for the Rules tab. When on, each row in the
    /// matching-presets list gains a "Next closest match: {Value} ({gap}σ)" suffix naming the
    /// runner-up value in the tree node's Category and how far the slice sits from it — the
    /// inline counterpart of the Match Presets tooltip's per-Category rival line. Off by
    /// default: the suffix costs a margin score for every rival value on every row, computed
    /// eagerly because the readout is inline rather than hover-deferred.</summary>
    public bool ShowRuleNodeClosestAssignment { get; set; }

    /// <summary>Fody-invoked reaction to the Show Closest Assignment toggle. Rebuilds the list
    /// (the suffix is baked into each row at build time, so an in-place refresh is the only
    /// way to add or drop it).</summary>
    private void OnShowRuleNodeClosestAssignmentChanged() => RefreshSelectedNodeMatchingPresets();

    /// <summary>Pushes the in-view rules' referenced measurements into the viewer overlay when
    /// <see cref="ShowRuleNodeMeasurements"/> is on; clears it (Measurements-grid fallback)
    /// otherwise. Scope is the temp-edited rule during a session, else <see cref="FilteredRules"/>.
    /// Name→definition mapping is first-row-wins, matching the runtime evaluator and the Match
    /// Presets overlay; referenced names with no surviving definition are silently skipped.</summary>
    private void RefreshRuleNodeMeasurementOverlay()
    {
        if (!ShowRuleNodeMeasurements)
        {
            UpdateSelectedMeasurements(Array.Empty<VM_MeasurementDefinition>());
            return;
        }

        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (TempEditBranch?.ParentRule is { } tempRule)
        {
            // Temp-edit session: the branch's own rule is the subject, so no descriptor-level
            // resolution (and no Category-default fallback) applies — draw exactly what that one
            // rule references, which is what the user is editing.
            VM_BodyTypeProfileEditor.AccumulateMeasurementNames(new[] { tempRule }, names, seen);
        }
        else
        {
            // Selected tree node. Routed through the shared resolver so a node sitting on a
            // Category's default value — which by construction has no rules, and so used to light
            // up nothing at all — falls back to every other rule in the Category. A Category-level
            // node already spans every rule, so the fallback is a no-op there.
            string nodeCategory = "";
            string nodeValue = "";
            switch (SelectedRuleTreeNode)
            {
                case VM_RuleTreeValueNode v:
                    nodeCategory = v.Category ?? "";
                    nodeValue = v.Value ?? "";
                    break;
                case VM_RuleTreeCategoryNode c:
                    nodeCategory = c.Category ?? "";
                    break;
            }
            foreach (var n in VM_BodyTypeProfileEditor.CollectDescriptorMeasurementNames(
                         Rules, nodeCategory, nodeValue, GetDefaultValueForCategory(nodeCategory)))
            {
                if (seen.Add(n)) names.Add(n);
            }
        }

        var byName = new Dictionary<string, VM_MeasurementDefinition>(StringComparer.Ordinal);
        foreach (var def in Measurements)
        {
            if (def == null || string.IsNullOrEmpty(def.Name)) continue;
            if (!byName.ContainsKey(def.Name)) byName[def.Name] = def;
        }

        var picked = new List<VM_MeasurementDefinition>();
        foreach (var n in names)
            if (byName.TryGetValue(n, out var d)) picked.Add(d);

        UpdateSelectedMeasurements(picked);
    }

    /// <summary>Inline-form input for "Add new Category" — bound to the Category TextBox below
    /// the tree. AddDescriptorCommand reads this together with <see cref="NewValueInput"/> and
    /// appends a TemplateDescriptor through the parent editor's AvailableDescriptors. The
    /// existing tree row "+" buttons also bind to AddDescriptorCommand with a category
    /// parameter so the user doesn't have to retype.</summary>
    public string NewCategoryInput { get; set; } = "";

    /// <summary>Inline-form input for "Add new Value". See <see cref="NewCategoryInput"/>.</summary>
    public string NewValueInput { get; set; } = "";

    /// <summary>Persisted draft annotations from the new Label-then-Suggest workflow. One entry
    /// per (preset, gender, weight) slice the user has touched. Edited directly (no VM wrapper)
    /// since the data is small and only mutated programmatically by the annotation editor.</summary>
    public ObservableCollection<PresetAnnotation> PresetAnnotations { get; } = new();

    /// <summary>Persisted UI prefs for the new tab (weight slots, column visibility, algorithm
    /// choices). Held by reference -- mutating fields on this instance and re-saving the parent
    /// settings file is enough to persist; no separate VM wrapper.</summary>
    public AnnotatorPreferences AnnotatorPrefs { get; private set; }

    /// <summary>Returns the persisted prefs, allocating a fresh instance on first access if the
    /// profile predates this feature. Always returns non-null.</summary>
    public AnnotatorPreferences GetOrCreateAnnotatorPrefs()
    {
        if (AnnotatorPrefs == null) AnnotatorPrefs = new AnnotatorPreferences();
        return AnnotatorPrefs;
    }

    /// <summary>Looks up the annotation for one (preset, gender, weight) slice. Returns null
    /// when the user has not annotated that slice yet.</summary>
    public PresetAnnotation FindAnnotation(string presetLabel, Gender gender, int weight)
    {
        if (string.IsNullOrEmpty(presetLabel)) return null;
        foreach (var pa in PresetAnnotations)
        {
            if (pa == null) continue;
            if (pa.Weight != weight) continue;
            if (pa.PresetGender != gender) continue;
            if (!string.Equals(pa.PresetLabel, presetLabel, StringComparison.Ordinal)) continue;
            return pa;
        }
        return null;
    }

    /// <summary>Rules that match the currently-loaded preset's live measurements, including drafts.
    /// Rebuilt every time <see cref="RefreshMeasurementValues"/> runs. Unlike the real classifier
    /// pipeline, this list ignores <see cref="VM_MeasurementRule.IsDraft"/> so the user can calibrate
    /// draft thresholds without promoting them.</summary>
    public ObservableCollection<VM_PreviewMatch> PreviewMatches { get; } = new();

    /// <summary>Human-readable summary shown above <see cref="PreviewMatches"/>.</summary>
    public string PreviewStatus { get; set; } = "";

    /// <summary>Descriptors that fired for the currently-previewed preset, captured by
    /// <see cref="RefreshPreviewDescriptors"/>. Read by each condition's live readout
    /// (<see cref="VM_MeasurementCondition.RefreshLiveReadout"/>) to resolve DescriptorRef Match /
    /// Not-Match against the same evaluation the preview pane uses.</summary>
    public HashSet<(string Category, string Value)> PreviewMatchedDescriptors { get; private set; } = new();

    /// <summary>True when the last <see cref="RefreshPreviewDescriptors"/> ran with live measurements
    /// (a preset is loaded in the viewer). Lets a condition readout distinguish "no preset loaded"
    /// (show "—") from "descriptor genuinely didn't fire" (show a real Match/Not-Match).</summary>
    public bool HasLivePreview { get; private set; }

    /// <summary>Re-derives the per-condition live readout for every rule condition. Called when the
    /// previewed preset changes so the green/red value badges track the loaded body.</summary>
    public void RefreshAllConditionReadouts()
    {
        foreach (var rule in Rules)
        {
            if (rule?.Groups == null) continue;
            foreach (var g in rule.Groups)
            {
                if (g?.Conditions == null) continue;
                foreach (var c in g.Conditions) c?.RefreshLiveReadout();
            }
        }
    }

    public VM_NamedKeyVertex? SelectedKeyVertex { get; set; }

    /// <summary>Multi-selection routing: takes the full KeyVertices DataGrid selection and
    /// asks the active viewer to mirror that selection in its Picks list (so every matching
    /// marker turns green, not just the one SelectedKeyVertex points at). Called from the
    /// DataGrid's SelectionChanged handler in the code-behind.</summary>
    public void SelectKeyVerticesInViewer(IEnumerable<VM_NamedKeyVertex> selected)
    {
        if (ActiveViewer == null) return;
        var keys = new List<(string, int)>();
        if (selected != null)
        {
            foreach (var kv in selected)
            {
                if (kv == null) continue;
                if (string.IsNullOrEmpty(kv.ShapeName)) continue;
                if (kv.VertexIndex < 0) continue;
                keys.Add((kv.ShapeName, kv.VertexIndex));
            }
        }
        ActiveViewer.BodyShape().RequestSelectPicksByShapeAndIndices(keys);
    }

    /// <summary>Currently highlighted measurement (the DataGrid's primary / last-focused row).
    /// Drives the colored-line overlay in the active viewer when no broader multi-selection is
    /// active. When the user multi-selects, <see cref="_selectedMeasurements"/> drives the overlay
    /// instead and this property tracks the focus row for live-value display / live-evaluator hookups.</summary>
    public VM_MeasurementDefinition? SelectedMeasurement { get; set; }

    /// <summary>Full set of measurements selected in the DataGrid (one or more). Populated by the
    /// code-behind's SelectionChanged handler via <see cref="UpdateSelectedMeasurements"/>. When
    /// non-empty, every entry contributes lines to the viewer overlay; when empty,
    /// <see cref="SelectedMeasurement"/> is used as a fallback.</summary>
    private List<VM_MeasurementDefinition> _selectedMeasurements = new();

    /// <summary>Multi-selection routing: replaces the tracked Measurements selection with the
    /// caller's list (typically the DataGrid's SelectedItems) and repaints the viewer's
    /// line overlay so every selected measurement is drawn at once. Suppressed while the
    /// bulge debug overlay owns the line channel; the toggle's off-handler restores the
    /// multi-selection highlight via <see cref="RefreshMeasurementHighlight"/>.</summary>
    public void UpdateSelectedMeasurements(IEnumerable<VM_MeasurementDefinition> selected)
    {
        _selectedMeasurements = selected?.Where(m => m != null).ToList() ?? new();
        if (!ShowBulgeOverlay) ScheduleMeasurementHighlight();
    }

    private bool _measurementHighlightScheduled;

    /// <summary>Runs <see cref="RefreshMeasurementHighlight"/> once at the end of the current dispatcher turn,
    /// however many selection signals arrive in it (the DataGrid's SelectedItem binding and its SelectionChanged
    /// event both fire per click). Synchronous when there is no running dispatcher (headless callers).</summary>
    private void ScheduleMeasurementHighlight()
    {
        var app = System.Windows.Application.Current;
        if (app == null || !app.Dispatcher.CheckAccess())
        {
            RefreshMeasurementHighlight();
            return;
        }
        if (_measurementHighlightScheduled) return;
        _measurementHighlightScheduled = true;
        app.Dispatcher.BeginInvoke(DispatcherPriority.DataBind, new Action(() =>
        {
            _measurementHighlightScheduled = false;
            if (!ShowBulgeOverlay) RefreshMeasurementHighlight();
        }));
    }

    /// <summary>Full set of key vertices currently highlighted in the KeyVertices DataGrid.
    /// Mirrors <see cref="_selectedMeasurements"/> for the Measurements tab — populated by the
    /// code-behind's SelectionChanged handler via <see cref="UpdateSelectedKeyVertices"/>.
    /// Used by the patch-export branch of <see cref="SaveKeyVerticesToJsonFile"/>: when a
    /// strict subset is selected, the export is written as a partial patch
    /// (<c>IsPatch: true</c>) containing only those rows.</summary>
    private List<VM_NamedKeyVertex> _selectedKeyVertices = new();

    /// <summary>Replaces the tracked KeyVertices selection with the caller's list (typically
    /// the DataGrid's SelectedItems). Called from the same code-behind handler that drives
    /// <see cref="SelectKeyVerticesInViewer"/> so the patch-export branch and the viewer
    /// highlight stay in sync.</summary>
    public void UpdateSelectedKeyVertices(IEnumerable<VM_NamedKeyVertex> selected)
    {
        _selectedKeyVertices = selected?.Where(k => k != null).ToList() ?? new();
    }

    /// <summary>Routes a per-row "open histogram" request from a <see cref="VM_MeasurementDefinition"/>
    /// up to the editor, which handles the cache-stale gate and the window construction.
    /// Kept as a one-line forwarder so the row VM doesn't need to know about the editor
    /// (the profile already does; the editor never appears in the row's binding context).</summary>
    public System.Threading.Tasks.Task OpenMeasurementHistogramAsync(VM_MeasurementDefinition definition)
        => _parent.OpenMeasurementHistogramAsync(this, definition);

    /// <summary>When true, key-vertex picks from any viewer add a new entry to this profile.</summary>
    public bool CapturePicks { get; set; } = false;

    /// <summary>When true, a captured pick is stored as a <see cref="KeyVertexStrategy.Coordinate"/> row
    /// (zeroed-space position, index-agnostic) instead of an Explicit row. Gated by <see cref="CapturePicks"/>
    /// like the Explicit flow; mutually a refinement of it, not an independent pick mode (the viewer's
    /// vertex-pick mode still has to be on to register a click).</summary>
    public bool PickAsCoordinate { get; set; } = false;

    /// <summary>Mirror of the viewer toolbar's <c>VM_CharacterViewer.ShowBulgeBinOverlay</c>
    /// checkbox, wired up in <see cref="AttachViewer"/>. When true, the editor draws one
    /// line per Y-bin used by the paired Pinch/Bulge X algorithm against the
    /// currently-editable bounding box, with the winner (largest width for Bulge, smallest
    /// for Pinch) drawn in cyan and the rest in white. Only renders for paired criteria;
    /// non-pair criteria leave the overlay empty. Replaces the SelectedMeasurement
    /// highlight while active; toggling off restores it.</summary>
    public bool ShowBulgeOverlay { get; set; } = false;

    /// <summary>Most recent viewer to fire a pick targeting this profile. Used for live measurement readouts.</summary>
    public VM_CharacterViewer? ActiveViewer { get; private set; }

    /// <summary>When the user selects a BoundingBox-strategy row in the KeyVertices grid the
    /// profile reopens that row's box in the viewer's pending-box editor so the user can
    /// refine it. This field tracks which row is being edited so the follow-up confirm
    /// updates it in place instead of appending a new row. Null when no edit session is active.</summary>
    private VM_NamedKeyVertex? _pendingBoxEditTarget;

    /// <summary>Region analog of <see cref="_pendingBoxEditTarget"/>: the region row whose box is open
    /// in the pending-box editor. When set, "Confirm as Region" UPDATES this row instead of adding a
    /// new one. Null = the pending box will create a new region on confirm. Cleared when the pending
    /// box is torn down (same subscription as the KV target).</summary>
    private VM_NamedRegion? _pendingRegionEditTarget;

    /// <summary>Deformed vertex positions of the shape whose region box is currently open, captured
    /// when the box was brought up against the deformed body. Needed by the "Show zeroed body" flip to
    /// re-express the pending box between deformed and zeroed space (ConvertBoxByVertexSet needs BOTH
    /// position sets, but the live mesh only yields whichever body is currently shown). Null when no
    /// region box is being edited.</summary>
    private OpenTK.Mathematics.Vector3[]? _pendingRegionDeformedPositions;

    /// <summary>The zeroed-space box the live pending box currently stands for — the region edit session's
    /// source of truth. Seeded from the region's STORED box when the session opens and replaced only when
    /// the user actually moves the box (see <see cref="_pendingRegionSyncedBox"/>). The "Show zeroed body"
    /// flip, the live overlay preview and Confirm all read it rather than re-converting the displayed box:
    /// ConvertBoxByVertexSet is not an exact inverse (each conversion re-captures a slightly larger vertex
    /// set), so round-tripping the displayed box grew it on every flip, and re-converting after a
    /// preset/weight change captures the wrong vertices ("Bad box"). Null when no region box session is
    /// active.</summary>
    private RegionVolumeEvaluator.RegionAabb? _pendingRegionZeroedBox;

    /// <summary>The pending-box coords exactly as the region edit session last wrote them (the framed
    /// display box, or the box a zeroed-body flip re-expressed). While the live pending box still equals
    /// this, the user hasn't touched it and <see cref="_pendingRegionZeroedBox"/> is authoritative; once
    /// they differ, the user moved the box and it is converted afresh. Null when no region box session is
    /// active.</summary>
    private RegionVolumeEvaluator.RegionAabb? _pendingRegionSyncedBox;

    /// <summary>Label of the preset loaded when the region edit session opened — the body
    /// <see cref="_pendingRegionDeformedPositions"/> was captured from, so the one a box moved in deformed
    /// space is converted against. Recorded as the region's "Defined On" when such an edit is confirmed.
    /// Null when no region box session is active.</summary>
    private string? _pendingRegionSessionPresetLabel;

    /// <summary>True while a region box is open and the body has been flipped to its zeroed state, so
    /// the pending-box coords are currently in ZEROED space (vs deformed). Tracks the viewer's
    /// PendingBoxShowZeroed for the region edit path so confirm/flip convert in the right direction.</summary>
    private bool _pendingRegionBoxIsZeroed;

    /// <summary>Subscription that re-expresses the region's pending box into the body space the flip
    /// toggle switched to. Rewired in <see cref="AttachViewer"/>.</summary>
    private IDisposable? _viewerShowZeroedSub;

    /// <summary>Subscription that clears <see cref="_pendingBoxEditTarget"/> whenever the
    /// viewer's pending box is torn down (user cancels, or confirm path finishes). Rewired
    /// in <see cref="AttachViewer"/> so the profile follows whichever viewer is bound.</summary>
    private IDisposable? _viewerHasPendingBoxSub;

    /// <summary>Subscription that re-resolves the pending-box pick preview (purple markers)
    /// whenever any of the pending-box inputs change — coords, criterion, shape, or pending
    /// flag. Rewired in <see cref="AttachViewer"/>.</summary>
    private IDisposable? _viewerPendingBoxPreviewSub;

    /// <summary>Subscription that mirrors the viewer toolbar's bulge-bin overlay checkbox
    /// into this profile's <see cref="ShowBulgeOverlay"/> so the editor's existing
    /// property-changed wiring drives the actual refresh.</summary>
    private IDisposable? _viewerBulgeOverlaySub;

    /// <summary>Binds this profile to the supplied viewer so live readouts and the
    /// measurement-line overlay target the right scene. Called by the editor when a
    /// preset is loaded in its embedded viewer.</summary>
    public void AttachViewer(VM_CharacterViewer viewer)
    {
        ActiveViewer = viewer;

        // A new viewer binding means a (possibly) different loaded mesh, so any baked region
        // resolutions are stale — drop them all so they re-resolve against the new mesh's sliders-0
        // geometry on the next refresh. (Per-entry mesh-hash guard in GetOrResolveRegion would catch
        // a topology change anyway, but clearing here keeps the cache from growing across rebinds.)
        InvalidateResolvedRegion(null);

        // Follow the new viewer's pending-box lifecycle. When HasPendingBox flips to false
        // (cancel, or post-confirm cleanup) drop any edit-session target so a subsequent
        // drag-picked box doesn't accidentally overwrite a stale row.
        _viewerHasPendingBoxSub?.Dispose();
        _viewerHasPendingBoxSub = viewer?.BodyShape()
            .WhenAnyValue(v => v.HasPendingBox)
            .Subscribe(hasBox =>
            {
                if (!hasBox)
                {
                    // A real Cancel (the Cancel button: no pick fired, not a programmatic teardown)
                    // reverts the vertex edits made since the session began. A confirm or a click-away
                    // does not.
                    if (!_regionPickFiredThisSession && !_suppressCancelRevert
                        && _regionSessionBaselineRegion != null && Regions.Contains(_regionSessionBaselineRegion))
                    {
                        ApplyRegionEditSnapshot(_regionSessionBaselineRegion, _regionSessionBaseline);
                        if (ReferenceEquals(_regionEditHistoryOwner, _regionSessionBaselineRegion))
                        {
                            _regionEditUndo.Clear();
                            _regionEditRedo.Clear();
                        }
                    }
                    _regionPickFiredThisSession = false;
                    _regionSessionBaseline = null;
                    _regionSessionBaselineRegion = null;

                    _pendingBoxEditTarget = null;
                    _pendingRegionEditTarget = null;
                    _pendingRegionDeformedPositions = null;
                    _pendingRegionZeroedBox = null;
                    _pendingRegionSyncedBox = null;
                    _pendingRegionSessionPresetLabel = null;
                    _pendingRegionBoxIsZeroed = false;
                }
            });

        // Region edit path: when the "Show zeroed body" flip toggles while a region box is open,
        // re-express the pending box into the body space now showing so it stays on the same anatomy.
        _viewerShowZeroedSub?.Dispose();
        _viewerShowZeroedSub = viewer?.BodyShape()
            .WhenAnyValue(v => v.PendingBoxShowZeroed)
            .Subscribe(showZeroed => OnPendingBoxShowZeroedFlipped(showZeroed));

        // Recompute the purple pick-preview markers whenever any pending-box input changes —
        // the user adjusting a coord spinner or swapping the criterion gets immediate visual
        // feedback for what Confirm would commit. Merging single-property streams (rather
        // than the 9-arg WhenAnyValue) keeps the wiring readable.
        _viewerBulgeOverlaySub?.Dispose();
        _viewerBulgeOverlaySub = viewer?.BodyShape()
            .WhenAnyValue(v => v.ShowBulgeBinOverlay)
            .Subscribe(b => ShowBulgeOverlay = b);

        _viewerPendingBoxPreviewSub?.Dispose();
        _viewerPendingBoxPreviewSub = viewer == null ? null : Observable.Merge(
            viewer.BodyShape().WhenAnyValue(v => v.HasPendingBox).Select(_ => 0),
            viewer.BodyShape().WhenAnyValue(v => v.PendingBoxShapeName).Select(_ => 0),
            viewer.BodyShape().WhenAnyValue(v => v.PendingBoxFinalCriterion).Select(_ => 0),
            viewer.BodyShape().WhenAnyValue(v => v.PendingBoxMinX).Select(_ => 0),
            viewer.BodyShape().WhenAnyValue(v => v.PendingBoxMaxX).Select(_ => 0),
            viewer.BodyShape().WhenAnyValue(v => v.PendingBoxMinY).Select(_ => 0),
            viewer.BodyShape().WhenAnyValue(v => v.PendingBoxMaxY).Select(_ => 0),
            viewer.BodyShape().WhenAnyValue(v => v.PendingBoxMinZ).Select(_ => 0),
            viewer.BodyShape().WhenAnyValue(v => v.PendingBoxMaxZ).Select(_ => 0)
        ).Subscribe(_ => RefreshPendingBoxPreview(viewer));
    }

    /// <summary>Re-runs <see cref="MeasurementMath.FindBestInBox"/> against the viewer's
    /// current pending-box state and pushes the resolved positions to
    /// <see cref="BodyShapeViewerExtension.SetPreviewPickMarkers"/>. Returns immediately and clears
    /// the preview when the pending box is dismissed, the shape isn't loaded, or the box is
    /// empty. Mirror-style authoring criteria expand into multiple resolutions; the synthetic
    /// rows are made each other's pair siblings so PinchPair / BulgePair criteria resolve via
    /// the joint-Y-slice path instead of the non-paired fallback.
    /// <para>For a non-mirror single-criterion edit (e.g. authoring just <c>BulgePairMinX</c>),
    /// the synthetic list contains only that one row — but if the profile already has the
    /// partner row (committed earlier with an identical box), we synthesize a sibling at the
    /// pending-box coords so the preview still runs the paired algorithm. Without this,
    /// preview falls back to the single-side variant in <see cref="MeasurementMath.FindBestInBox"/>
    /// and shows a marker at a different Y than what the committed resolve would produce.</para></summary>
    private void RefreshPendingBoxPreview(VM_CharacterViewer? viewer)
    {
        if (viewer == null) return;
        if (!viewer.BodyShape().HasPendingBox) { viewer.BodyShape().SetPreviewPickMarkers(null); return; }

        // Region edit: the purple key-vertex pick-preview (a single-vertex extremum) is meaningless
        // for a region box. Clear it and instead live-refresh the region's own cyan cap-loop overlay
        // from the edited pending coords, so adjusting the box updates the region preview in place.
        if (_pendingRegionEditTarget != null)
        {
            viewer.BodyShape().SetPreviewPickMarkers(null);
            RefreshSelectedRegionFromPendingBox(viewer);
            return;
        }

        var shapeName = viewer.BodyShape().PendingBoxShapeName ?? "";
        if (string.IsNullOrEmpty(shapeName)) { viewer.BodyShape().SetPreviewPickMarkers(null); return; }

        var positions = viewer.GetShapePositions(shapeName);
        if (positions == null || positions.Length == 0) { viewer.BodyShape().SetPreviewPickMarkers(null); return; }

        var boxMin = new OpenTK.Mathematics.Vector3(viewer.BodyShape().PendingBoxMinX, viewer.BodyShape().PendingBoxMinY, viewer.BodyShape().PendingBoxMinZ);
        var boxMax = new OpenTK.Mathematics.Vector3(viewer.BodyShape().PendingBoxMaxX, viewer.BodyShape().PendingBoxMaxY, viewer.BodyShape().PendingBoxMaxZ);

        var criteria = ExpandSelectionToPersistedCriteria(viewer.BodyShape().PendingBoxFinalCriterion);
        var synthetics = criteria.Select(c => new NamedKeyVertex
        {
            ShapeName = shapeName,
            Strategy = KeyVertexStrategy.BoundingBox,
            BoxMinX = boxMin.X, BoxMinY = boxMin.Y, BoxMinZ = boxMin.Z,
            BoxMaxX = boxMax.X, BoxMaxY = boxMax.Y, BoxMaxZ = boxMax.Z,
            Criterion = c,
        }).ToList();

        // Pair-criterion preview fallback: for each synthetic whose paired partner isn't
        // already in synthetics, look in the profile's KeyVertices for a row with the same
        // shape and the partner criterion. If found, synthesize a partner stub at the
        // pending-box coords so FindPairSibling (which requires exact box-coord match)
        // succeeds. The stub is only used for sibling lookup — we don't add it to the
        // displayed-marker iteration below, so the preview only renders dots for the
        // criteria the user is actually editing.
        var siblingPool = new List<NamedKeyVertex>(synthetics);
        foreach (var s in synthetics)
        {
            if (!MeasurementMath.IsPairCriterion(s.Criterion)) continue;
            var partnerCrit = MeasurementMath.PartnerCriterion(s.Criterion);
            bool alreadyInSynthetics = false;
            foreach (var existing in synthetics)
            {
                if (existing.Criterion == partnerCrit) { alreadyInSynthetics = true; break; }
            }
            if (alreadyInSynthetics) continue;
            bool partnerExistsInProfile = false;
            foreach (var kv in KeyVertices)
            {
                if (kv == null) continue;
                if (kv.Strategy != KeyVertexStrategy.BoundingBox) continue;
                if (kv.Criterion != partnerCrit) continue;
                if (!string.Equals(kv.ShapeName, s.ShapeName, StringComparison.OrdinalIgnoreCase)) continue;
                partnerExistsInProfile = true;
                break;
            }
            if (!partnerExistsInProfile) continue;
            siblingPool.Add(new NamedKeyVertex
            {
                ShapeName = s.ShapeName,
                Strategy = KeyVertexStrategy.BoundingBox,
                BoxMinX = s.BoxMinX, BoxMinY = s.BoxMinY, BoxMinZ = s.BoxMinZ,
                BoxMaxX = s.BoxMaxX, BoxMaxY = s.BoxMaxY, BoxMaxZ = s.BoxMaxZ,
                Criterion = partnerCrit,
            });
        }

        Func<NamedKeyVertex, NamedKeyVertex?> findSibling =
            self => MeasurementMath.FindPairSibling(self, siblingPool);

        // Bone-info is only consulted when one of the synthetics uses a BoneTransition criterion;
        // fetch lazily so the common Pinch/Bulge/AxisExtremum preview paths don't pay for it.
        int[]? previewBoneIndices = null;
        float[]? previewBoneWeights = null;
        bool boneFetched = false;

        var resolved = new List<OpenTK.Mathematics.Vector3>(synthetics.Count);
        foreach (var s in synthetics)
        {
            if (MeasurementMath.IsBoneTransitionCriterion(s.Criterion) && !boneFetched)
            {
                (previewBoneIndices, previewBoneWeights) = viewer.GetShapeBoneInfo(shapeName);
                boneFetched = true;
            }
            int? idx = MeasurementMath.FindBestInBox(positions, s, s.Criterion, findSibling, previewBoneIndices, previewBoneWeights);
            if (idx == null) continue;
            if (idx.Value < 0 || idx.Value >= positions.Length) continue;
            resolved.Add(positions[idx.Value]);
        }
        viewer.BodyShape().SetPreviewPickMarkers(resolved);

        // The debug overlay reads the same pending-box state, so re-run it whenever the
        // preview refreshes. Internal guard makes this a no-op when the toggle is off.
        if (ShowBulgeOverlay) RefreshBulgeOverlay();
    }

    /// <summary>While a region box is being edited, resolve the LIVE pending-box coords into a
    /// transient region and push its cyan cap-loop overlay (and solid, in Solid view mode), so
    /// adjusting the box spinners updates the region preview in place — before Confirm. The pending box
    /// is mapped to zeroed space by <see cref="ResolvePendingRegionZeroedBox"/>, the same resolution
    /// Confirm uses, so the preview shows exactly the region Confirm will store. Positions for
    /// evaluation come from the currently-shown mesh.</summary>
    private void RefreshSelectedRegionFromPendingBox(VM_CharacterViewer viewer)
    {
        var target = _pendingRegionEditTarget;
        if (target == null) { return; }

        var shapeName = viewer.BodyShape().PendingBoxShapeName ?? "";
        if (string.IsNullOrEmpty(shapeName)) { viewer.BodyShape().ClearRegionOverlay(); return; }

        int weight = target.DefiningWeight >= 0 ? target.DefiningWeight : (_parent?.PreviewWeight ?? 0);
        var zeroed = viewer.BodyShape().GetZeroedShapePositions(shapeName, weight);
        var shown = viewer.GetShapePositions(shapeName); // body currently displayed (deformed or zeroed)
        if (zeroed == null || zeroed.Length == 0) { viewer.BodyShape().ClearRegionOverlay(); return; }

        // Current pending box, in the space the session last put it in (tracked, not read off the viewer's
        // flag, so a flip that is mid-flight still resolves the coords in the space they are actually in).
        var pendingBox = new RegionVolumeEvaluator.RegionAabb(
            new OpenTK.Mathematics.Vector3(viewer.BodyShape().PendingBoxMinX, viewer.BodyShape().PendingBoxMinY, viewer.BodyShape().PendingBoxMinZ),
            new OpenTK.Mathematics.Vector3(viewer.BodyShape().PendingBoxMaxX, viewer.BodyShape().PendingBoxMaxY, viewer.BodyShape().PendingBoxMaxZ));
        var zeroedBox = ResolvePendingRegionZeroedBox(viewer, shapeName, weight, pendingBox, _pendingRegionBoxIsZeroed)
            ?? pendingBox;

        // Resolve a transient region from the live box (not cached — it changes every spinner tick).
        var model = target.DumpToModel();
        model.BoxMinX = zeroedBox.Min.X; model.BoxMinY = zeroedBox.Min.Y; model.BoxMinZ = zeroedBox.Min.Z;
        model.BoxMaxX = zeroedBox.Max.X; model.BoxMaxY = zeroedBox.Max.Y; model.BoxMaxZ = zeroedBox.Max.Z;
        var resolved = RegionVolumeEvaluator.ResolveRegions(
            new[] { model },
            s => viewer.BodyShape().GetZeroedShapePositions(s, weight),
            s => viewer.GetShapeIndices(s));

        // Evaluate the transient region against the CURRENTLY SHOWN body so the overlay sits on it.
        var evalPositions = shown ?? zeroed;
        var matched = MatchRegionEditsForOverlay(viewer, model);
        if (!resolved.TryGetValue(model.Name, out var rr) || rr == null || !rr.IsValid)
        {
            ShowUnresolvedRegionOverlay(viewer, model.ShapeName, evalPositions, matched);
            return;
        }
        PushRegionOverlay(viewer, rr, evalPositions, matched);
    }

    /// <summary>Expands an authoring-time <see cref="BoxCriterionSelection"/> into the one
    /// or two persisted <see cref="BoundingBoxCriterion"/> values it would materialize as
    /// rows on Confirm. Mirror shortcuts return both sides; everything else returns the
    /// matching single value. Kept aligned with the editor's mirrorPair switch in
    /// <see cref="OnBoxPickedFromViewer"/> — both need to map shortcuts to the same persisted
    /// pair, just consumed differently.</summary>
    private static IReadOnlyList<BoundingBoxCriterion> ExpandSelectionToPersistedCriteria(BoxCriterionSelection sel) => sel switch
    {
        BoxCriterionSelection.MirrorX              => new[] { BoundingBoxCriterion.MaxX,           BoundingBoxCriterion.MinX },
        BoxCriterionSelection.MirrorY              => new[] { BoundingBoxCriterion.MaxY,           BoundingBoxCriterion.MinY },
        BoxCriterionSelection.MirrorZ              => new[] { BoundingBoxCriterion.MaxZ,           BoundingBoxCriterion.MinZ },
        BoxCriterionSelection.MirrorPinchX         => new[] { BoundingBoxCriterion.PinchPairMaxX,  BoundingBoxCriterion.PinchPairMinX },
        BoxCriterionSelection.MirrorBulgeX         => new[] { BoundingBoxCriterion.BulgePairMaxX,  BoundingBoxCriterion.BulgePairMinX },
        BoxCriterionSelection.MirrorPinchZ         => new[] { BoundingBoxCriterion.PinchPairMaxZ,  BoundingBoxCriterion.PinchPairMinZ },
        BoxCriterionSelection.MirrorBulgeZ         => new[] { BoundingBoxCriterion.BulgePairMaxZ,  BoundingBoxCriterion.BulgePairMinZ },
        BoxCriterionSelection.MinYMirroredAcrossX  => new[] { BoundingBoxCriterion.MinYRightOfX,   BoundingBoxCriterion.MinYLeftOfX },
        BoxCriterionSelection.MaxYMirroredAcrossX  => new[] { BoundingBoxCriterion.MaxYRightOfX,   BoundingBoxCriterion.MaxYLeftOfX },
        BoxCriterionSelection.MinZMirroredAcrossX  => new[] { BoundingBoxCriterion.MinZRightOfX,   BoundingBoxCriterion.MinZLeftOfX },
        BoxCriterionSelection.MaxZMirroredAcrossX  => new[] { BoundingBoxCriterion.MaxZRightOfX,   BoundingBoxCriterion.MaxZLeftOfX },
        BoxCriterionSelection.MirrorBoneTransitionX => new[] { BoundingBoxCriterion.BoneTransitionPairMaxX, BoundingBoxCriterion.BoneTransitionPairMinX },
        _                                          => new[] { (BoundingBoxCriterion)sel },
    };

    public RelayCommand AddMeasurement { get; }
    public RelayCommand AddRule { get; }
    public RelayCommand CaptureFingerprintFromActiveViewer { get; }
    public RelayCommand RemoveSelectedKeyVertex { get; }
    public RelayCommand AddKeyVertexFromRegion { get; }
    public RelayCommand ShowPicksInViewer { get; }
    public RelayCommand CaptureSelectedPicks { get; }
    public RelayCommand SaveMeasurementsToCsv { get; }
    public RelayCommand CopyMeasurementsToClipboard { get; }
    public RelayCommand SaveAllMeasurementsToCsv { get; }
    public RelayCommand SaveAllMeasurementHistogramsToCsv { get; }
    public RelayCommand SaveDescriptorMatchesToCsv { get; }
    public RelayCommand SaveKeyVerticesToJson { get; }
    public RelayCommand LoadKeyVerticesFromJson { get; }
    public RelayCommand SaveMeasurementsToJson { get; }
    public RelayCommand SaveMeasurementsPatchToJson { get; }
    public RelayCommand LoadMeasurementsFromJson { get; }
    public RelayCommand SaveRulesToJson { get; }
    public RelayCommand SaveRulesPatchToJson { get; }
    public RelayCommand SaveRulesPatchWithDeletesToJson { get; }
    public RelayCommand LoadRulesFromJson { get; }
    public RelayCommand AddDescriptorCommand { get; }
    public RelayCommand DeleteSelectedTreeNodeCommand { get; }

    public IEnumerable<string> AvailableMeasurementNames => Measurements.Select(m => m.Name).Where(n => !string.IsNullOrEmpty(n));

    /// <summary>Slider names the Rules tab's Slider-condition pickers offer: this body type's registry
    /// catalog, plus the names found only in preset XMLs when <see cref="ShowPresetOnlySliders"/> is on,
    /// plus every slider a condition already references. One shared, diff-reconciled collection so
    /// open pickers keep their selection (<see cref="SliderNameCatalog.ReconcileSliderNameCollection"/>).</summary>
    public ObservableCollection<string> AvailableSliderNames { get; } = new();

    /// <summary>Session-only toggle: also offer slider names found only in preset XMLs (mostly outfit
    /// zap/squeeze sliders embedded in presets).</summary>
    public bool ShowPresetOnlySliders { get; set; }

    /// <summary>Checkbox caption, with how many names the toggle would add.</summary>
    public string ShowPresetOnlySlidersLabel { get; private set; } = "Show preset-only sliders";

    private void OnShowPresetOnlySlidersChanged() => RebuildAvailableSliderNames();

    /// <summary>Recomputes <see cref="AvailableSliderNames"/> from the slider catalog and the rules.</summary>
    public void RebuildAvailableSliderNames()
    {
        var catalog = _parent?.SliderNames;
        var catalogNames = catalog?.CatalogSliders(BodyTypeName ?? "") ?? Array.Empty<string>();
        var presetNames = catalog?.PresetSliders(BodyTypeName ?? "") ?? Array.Empty<string>();
        var referenced = Rules.SelectMany(r => r.Groups).SelectMany(g => g.Conditions)
            .Where(c => c.Kind == MeasurementConditionKind.Slider).Select(c => c.SliderName);
        bool showAll = ShowPresetOnlySliders || catalogNames.Count == 0;
        SliderNameCatalog.ReconcileSliderNameCollection(AvailableSliderNames,
            SliderNameCatalog.BuildVisibleSliderNames(catalogNames, presetNames, referenced, showAll));
        int presetOnly = presetNames.Count(n => !catalogNames.Contains(n, StringComparer.OrdinalIgnoreCase));
        ShowPresetOnlySlidersLabel = "Show preset-only sliders (" + presetOnly + ")";
    }

    /// <summary>Slider values of the previewed preset at the preview weight (the Sliders tab's unsaved
    /// edits included), for the Slider conditions' live readouts.</summary>
    internal SliderSample? PreviewSliderSample => _parent == null ? null : SliderSample.For(_parent.PreviewPresetModel, _parent.PreviewWeight);

    public IEnumerable<string> AvailableKeyVertexNames => KeyVertices.Select(k => k.Name).Where(n => !string.IsNullOrEmpty(n));

    /// <summary>Region names available to a RegionVolume measurement's Region dropdown (the region
    /// analog of <see cref="AvailableKeyVertexNames"/>). Empty names are filtered so the dropdown
    /// only offers nameable references.</summary>
    public IEnumerable<string> AvailableRegionNames => Regions.Select(r => r.Name).Where(n => !string.IsNullOrEmpty(n));

    /// <summary>Refreshes the region-name dropdowns on every row that sources its list from
    /// <see cref="AvailableRegionNames"/> (key-vertex rows and measurement rows). Those getters delegate
    /// to this VM's <see cref="Regions"/> collection, a cross-object dependency Fody can't see, so the
    /// item lists must be re-pushed by hand whenever the set of region names changes — a region added,
    /// removed, or renamed. Without this the dropdowns keep their first-bind snapshot.</summary>
    private void NotifyAvailableRegionNamesChanged()
    {
        foreach (var k in KeyVertices) k.ManuallyRaisePropertyChanged(nameof(VM_NamedKeyVertex.AvailableRegionNames));
        foreach (var m in Measurements) m.ManuallyRaisePropertyChanged(nameof(VM_MeasurementDefinition.AvailableRegionNames));
    }

    public ObservableCollection<string> AvailableBodyTypeNames => _parent.AvailableBodyTypeNames;
    public ObservableCollection<BodyShapeDescriptor.LabelSignature> AvailableDescriptors => _parent.AvailableDescriptors;

    /// <summary>Distinct, alphabetized Category names from <see cref="AvailableDescriptors"/>,
    /// for the Rules tab Descriptor Category dropdown. The dropdown is strict (non-editable),
    /// so this list must include every Category referenced by any current rule — see
    /// Settings_OBody.TemplateDescriptors as the source of truth.</summary>
    public IEnumerable<string> AvailableDescriptorCategories =>
        AvailableDescriptors
            .Select(d => d.Category)
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(c => c, StringComparer.Ordinal);

    /// <summary>Values defined for a given Category in <see cref="AvailableDescriptors"/>.
    /// Empty when <paramref name="category"/> is null/blank or unknown. The Rules tab
    /// Descriptor Value dropdown filters via this so the user can't pair a Category with
    /// a Value that doesn't exist as a TemplateDescriptor.</summary>
    public IEnumerable<string> AvailableDescriptorValuesFor(string category)
    {
        if (string.IsNullOrWhiteSpace(category)) return Array.Empty<string>();
        return AvailableDescriptors
            .Where(d => string.Equals(d.Category, category, StringComparison.Ordinal))
            .Select(d => d.Value)
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(v => v, StringComparer.Ordinal);
    }

    /// <summary>The default descriptor Value configured for <paramref name="category"/>, or "" when
    /// the Category has no default. Reads the canonical <see cref="_defaultValueByCategory"/> map so
    /// the answer is stable across <see cref="RebuildRuleTree"/>. Called by every
    /// <see cref="VM_RuleTreeValueNode"/> to compute its <c>IsDefault</c> / <c>ShowMakeDefault</c>.</summary>
    public string GetDefaultValueForCategory(string category)
    {
        if (string.IsNullOrEmpty(category)) return "";
        return _defaultValueByCategory.TryGetValue(category, out var v) ? v ?? "" : "";
    }

    /// <summary>Sets (or, when <paramref name="value"/> is null/blank, clears) the default descriptor
    /// Value for <paramref name="category"/>. At most one default per Category — setting a new Value
    /// replaces whatever was previously default, which is exactly the "checking Make Default un-defaults
    /// the prior value" behavior the Rules tab needs. No-ops when nothing changes. On a real change it
    /// re-signals every tree node in the affected Category (so all siblings' checkbox state + visibility
    /// refresh at once) and marks scan results stale, since the default changes which descriptors
    /// presets derive (the debounced cache-rederive picks it up — see <see cref="MarkScanResultsStale"/>).</summary>
    public void SetDefaultValueForCategory(string category, string value)
    {
        if (string.IsNullOrEmpty(category)) return;
        string newVal = value?.Trim() ?? "";
        string curVal = GetDefaultValueForCategory(category);
        if (string.Equals(curVal, newVal, StringComparison.Ordinal)) return;

        if (string.IsNullOrEmpty(newVal)) _defaultValueByCategory.Remove(category);
        else _defaultValueByCategory[category] = newVal;

        RefreshDefaultStateForCategory(category);
        MarkScanResultsStale();
    }

    /// <summary>Snapshot of every (Category → default Value) this profile carries.</summary>
    internal IReadOnlyDictionary<string, string> GetDefaultValuesByCategory() =>
        new Dictionary<string, string>(_defaultValueByCategory, StringComparer.Ordinal);

    /// <summary>Re-raises <c>IsDefault</c> / <c>ShowMakeDefault</c> change notifications on every
    /// value node under <paramref name="category"/>'s tree node. Those properties are computed from
    /// <see cref="_defaultValueByCategory"/> (backing state outside the node), so Fody can't auto-notify
    /// when a sibling flips the default — this hand-signals all of them after a default change.</summary>
    private void RefreshDefaultStateForCategory(string category)
    {
        foreach (var catNode in RuleTreeCategories)
        {
            if (catNode == null || !string.Equals(catNode.Category, category, StringComparison.Ordinal)) continue;
            foreach (var valNode in catNode.Values) valNode?.RefreshDefaultState();
            break;
        }
    }

    /// <summary>Returns the subset of <see cref="AvailableDescriptors"/> that the
    /// <c>DescriptorRef</c> condition at <c>(ruleIdx, groupIdx, condIdx)</c> can safely
    /// reference without creating a cycle in the rule-dependency graph. The editing
    /// condition's existing ref is temporarily cleared before the check, so changing the
    /// ref from one valid target to another is always allowed (only the new candidate's
    /// cycle-ness is evaluated). Hand-edited cycles already present in the JSON are
    /// detected during the same scan — those rules drop out of the "safe" set too, so
    /// the user can't add new edges that perpetuate them.</summary>
    public IEnumerable<(string Category, string Value)> GetSafeDescriptorRefsForCondition(
        int ruleIdx, int groupIdx, int condIdx)
    {
        var dumped = Rules.Select(r => r.DumpToModel()).ToList();

        // Clear the editing condition's existing ref so cycle detection treats this slot as
        // "currently empty". Bounds-check at every level — out-of-range indices just skip
        // the clear, which is still correct (the dropdown then sees the existing edge as
        // part of the graph; not ideal but not unsafe).
        if (ruleIdx >= 0 && ruleIdx < dumped.Count)
        {
            var rule = dumped[ruleIdx];
            if (rule?.GroupsORlogic != null
                && groupIdx >= 0 && groupIdx < rule.GroupsORlogic.Count)
            {
                var group = rule.GroupsORlogic[groupIdx];
                if (group?.ConditionsANDlogic != null
                    && condIdx >= 0 && condIdx < group.ConditionsANDlogic.Count)
                {
                    var cond = group.ConditionsANDlogic[condIdx];
                    if (cond != null && cond.Kind == MeasurementConditionKind.DescriptorRef)
                    {
                        cond.RefCategory = "";
                        cond.RefValue = "";
                    }
                }
            }
        }

        var safe = new List<(string Category, string Value)>();
        foreach (var d in AvailableDescriptors)
        {
            if (string.IsNullOrEmpty(d.Category) || string.IsNullOrEmpty(d.Value)) continue;
            if (RuleDependencyOrder.WouldCreateCycle(dumped, ruleIdx, d.Category, d.Value)) continue;
            safe.Add((d.Category, d.Value));
        }
        return safe;
    }

    /// <summary>Index of <paramref name="rule"/> in the editor-side rule collection, or
    /// <c>-1</c> if not found. Used by cycle-safe descriptor-ref enumeration to identify
    /// which rule is being edited.</summary>
    public int IndexOfRule(VM_MeasurementRule rule) => Rules.IndexOf(rule);

    public void OnVertexPickedFromViewer(VM_CharacterViewer viewer, BodyShapeViewerExtension.KeyVertexPick pick)
    {
        ActiveViewer = viewer;

        var shapeName = pick.Mesh?.ShapeName ?? "";
        // Dedup: if we already have this (shape, index), just select the existing row so
        // the user sees which entry matches the click instead of appending a duplicate.
        var existing = KeyVertices.FirstOrDefault(k =>
            k.VertexIndex == pick.VertexIndex
            && string.Equals(k.ShapeName ?? "", shapeName, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            SelectedKeyVertex = existing;
            return;
        }

        var model = new NamedKeyVertex
        {
            Name = NextDefaultName("KV", KeyVertices.Select(k => k.Name)),
            ShapeName = shapeName,
            VertexIndex = pick.VertexIndex,
        };
        // "Pick as Coordinate": store the picked vertex as an index-agnostic zeroed-space anchor
        // (re-matched to the nearest zeroed vertex at evaluation). The position is captured from the
        // sliders-0 weight-0 mesh; the picked index is kept only as the match hint.
        if (PickAsCoordinate)
        {
            model.Strategy = KeyVertexStrategy.Coordinate;
            if (TryCaptureZeroedCoord(viewer, shapeName, pick.VertexIndex, out var cx, out var cy, out var cz))
            {
                model.CoordX = cx; model.CoordY = cy; model.CoordZ = cz;
            }
        }
        var vm = new VM_NamedKeyVertex(model, this);
        KeyVertices.Add(vm);
        SelectedKeyVertex = vm;

        RefreshMeasurementValues();
    }

    /// <summary>Reads a vertex's zeroed-space (sliders-0, weight-0) position from <paramref name="viewer"/>
    /// for capturing a <see cref="KeyVertexStrategy.Coordinate"/> anchor. Returns false (zeroed outputs) when
    /// the viewer/shape isn't available or the index is out of range — the caller then leaves the anchor
    /// unset, to be filled on the next marker refresh once geometry is present.</summary>
    private static bool TryCaptureZeroedCoord(VM_CharacterViewer viewer, string shapeName, int vertexIndex, out float x, out float y, out float z)
    {
        x = y = z = 0f;
        if (viewer == null || string.IsNullOrEmpty(shapeName) || vertexIndex < 0) return false;
        var zeroed = viewer.BodyShape().GetZeroedShapePositions(shapeName, 0);
        if (zeroed == null || vertexIndex >= zeroed.Length) return false;
        var p = zeroed[vertexIndex];
        x = p.X; y = p.Y; z = p.Z;
        return true;
    }

    /// <summary>
    /// Receives a bounding-box authoring drag from the viewer. <c>Mirror*</c> criteria
    /// materialize two paired <see cref="VM_NamedKeyVertex"/> rows sharing the same AABB
    /// with opposite single-axis <see cref="BoundingBoxCriterion"/>s so one drag can
    /// author both sides of a symmetric landmark pair. Single-axis criteria create one
    /// row. Names default to sequential placeholders — the user renames afterwards.
    /// <para>When <see cref="_pendingBoxEditTarget"/> is set the confirm was for an edit
    /// session on an existing row (opened by selecting a BoundingBox row); the target is
    /// updated in place instead of appending. A mirror criterion during edit updates the
    /// target with the primary half and appends the partner row. A
    /// <see cref="BodyShapeViewerExtension.KeyVertexBoxPick.IsDuplicate"/> pick (from "Confirm as
    /// Duplicate") always forks to a new row even with an edit session active, leaving the
    /// edit target intact so a later regular Confirm still updates the original.</para>
    /// </summary>
    public void OnBoxPickedFromViewer(VM_CharacterViewer viewer, BodyShapeViewerExtension.KeyVertexBoxPick pick)
    {
        ActiveViewer = viewer;
        _regionPickFiredThisSession = true; // a Confirm was clicked (even if the guard below cancels it,
                                            // the user pressed a Confirm, not the Cancel button)

        // Guard: a region box-edit session is active but the user clicked a bounding-box / key-vertex
        // Confirm (the green "Confirm" or "Confirm as Duplicate") instead of "Confirm as Region". That
        // would silently create a key vertex and drop the region edit. Ask what they meant.
        if (_pendingRegionEditTarget != null)
        {
            var regionName = _pendingRegionEditTarget.Name;
            var choice = System.Windows.MessageBox.Show(
                $"You're editing the region \"{regionName}\", but you clicked a Confirm that creates a " +
                "Key Vertex bounding box, not a region.\n\n" +
                "  Yes    →  Update the region \"" + regionName + "\" with this box instead\n" +
                "  No     →  Create a Key Vertex anyway\n" +
                "  Cancel →  Do nothing",
                "Confirming a region edit as a bounding box",
                System.Windows.MessageBoxButton.YesNoCancel,
                System.Windows.MessageBoxImage.Warning,
                System.Windows.MessageBoxResult.Yes);

            if (choice == System.Windows.MessageBoxResult.Cancel) return;
            if (choice == System.Windows.MessageBoxResult.Yes)
            {
                // Re-route to the region update path. Strip IsDuplicate so it updates the edited row
                // rather than forking, regardless of which key-vertex confirm was clicked.
                var regionPick = new BodyShapeViewerExtension.KeyVertexBoxPick(
                    pick.ShapeName, pick.BoxMin, pick.BoxMax, pick.Criterion, isDuplicate: false);
                OnRegionBoxPickedFromViewer(viewer, regionPick);
                return;
            }
            // No → fall through and create the key vertex as clicked.
        }

        var shapeName = pick.ShapeName ?? "";
        bool isMirror =
            pick.Criterion == BoxCriterionSelection.MirrorX ||
            pick.Criterion == BoxCriterionSelection.MirrorY ||
            pick.Criterion == BoxCriterionSelection.MirrorZ ||
            pick.Criterion == BoxCriterionSelection.MirrorPinchX ||
            pick.Criterion == BoxCriterionSelection.MirrorBulgeX ||
            pick.Criterion == BoxCriterionSelection.MirrorPinchZ ||
            pick.Criterion == BoxCriterionSelection.MirrorBulgeZ ||
            pick.Criterion == BoxCriterionSelection.MinYMirroredAcrossX ||
            pick.Criterion == BoxCriterionSelection.MaxYMirroredAcrossX ||
            pick.Criterion == BoxCriterionSelection.MinZMirroredAcrossX ||
            pick.Criterion == BoxCriterionSelection.MaxZMirroredAcrossX ||
            pick.Criterion == BoxCriterionSelection.MirrorBoneTransitionX;

        // MirrorPinchX / MirrorBulgeX expand into the *paired* criteria so the two generated rows
        // resolve jointly (same Y-slice) and a PointDistance across them measures true horizontal
        // thickness. Single-side PinchMin/MaxX and BulgeMin/MaxX remain available for manual use
        // and for loading legacy profiles that stored those values directly.
        // Min/Max{Y,Z}MirroredAcrossX expand into LeftOfX/RightOfX rows that share the full box but
        // each scans only its half of X=0 — one anchor per side of the body for paired top/bottom
        // (Y) or front/back (Z) landmarks.
        (BoundingBoxCriterion a, BoundingBoxCriterion b)? mirrorPair = isMirror
            ? pick.Criterion switch
            {
                BoxCriterionSelection.MirrorX              => (BoundingBoxCriterion.MaxX,           BoundingBoxCriterion.MinX),
                BoxCriterionSelection.MirrorY              => (BoundingBoxCriterion.MaxY,           BoundingBoxCriterion.MinY),
                BoxCriterionSelection.MirrorZ              => (BoundingBoxCriterion.MaxZ,           BoundingBoxCriterion.MinZ),
                BoxCriterionSelection.MirrorPinchX         => (BoundingBoxCriterion.PinchPairMaxX,  BoundingBoxCriterion.PinchPairMinX),
                BoxCriterionSelection.MirrorBulgeX         => (BoundingBoxCriterion.BulgePairMaxX,  BoundingBoxCriterion.BulgePairMinX),
                BoxCriterionSelection.MirrorPinchZ         => (BoundingBoxCriterion.PinchPairMaxZ,  BoundingBoxCriterion.PinchPairMinZ),
                BoxCriterionSelection.MirrorBulgeZ         => (BoundingBoxCriterion.BulgePairMaxZ,  BoundingBoxCriterion.BulgePairMinZ),
                BoxCriterionSelection.MinYMirroredAcrossX  => (BoundingBoxCriterion.MinYRightOfX,   BoundingBoxCriterion.MinYLeftOfX),
                BoxCriterionSelection.MaxYMirroredAcrossX  => (BoundingBoxCriterion.MaxYRightOfX,   BoundingBoxCriterion.MaxYLeftOfX),
                BoxCriterionSelection.MinZMirroredAcrossX  => (BoundingBoxCriterion.MinZRightOfX,   BoundingBoxCriterion.MinZLeftOfX),
                BoxCriterionSelection.MaxZMirroredAcrossX  => (BoundingBoxCriterion.MaxZRightOfX,   BoundingBoxCriterion.MaxZLeftOfX),
                BoxCriterionSelection.MirrorBoneTransitionX => (BoundingBoxCriterion.BoneTransitionPairMaxX, BoundingBoxCriterion.BoneTransitionPairMinX),
                _                                          => (BoundingBoxCriterion.MaxZRightOfX,   BoundingBoxCriterion.MaxZLeftOfX),
            }
            : null;

        var editTarget = _pendingBoxEditTarget;
        // Guard against the row being deleted mid-edit; drop stale target, fall through to
        // the new-row path so the pick isn't lost.
        if (editTarget != null && !KeyVertices.Contains(editTarget))
        {
            editTarget = null;
            _pendingBoxEditTarget = null;
        }

        // "Confirm as Duplicate" always forks to a new row, even when an edit session is
        // active. The edit-session target is preserved (not cleared) so a follow-up regular
        // Confirm can still update the originally-selected row.
        if (pick.IsDuplicate)
        {
            editTarget = null;
        }

        var newRows = new List<VM_NamedKeyVertex>();
        if (editTarget != null)
        {
            var primaryCrit = mirrorPair?.a ?? (BoundingBoxCriterion)pick.Criterion;
            UpdateBoxRow(editTarget, shapeName, pick.BoxMin, pick.BoxMax, primaryCrit);
            newRows.Add(editTarget);
            if (mirrorPair.HasValue)
            {
                newRows.Add(AddBoxRow(shapeName, pick.BoxMin, pick.BoxMax, mirrorPair.Value.b));
            }
            _pendingBoxEditTarget = null;
        }
        else if (mirrorPair.HasValue)
        {
            newRows.Add(AddBoxRow(shapeName, pick.BoxMin, pick.BoxMax, mirrorPair.Value.a));
            newRows.Add(AddBoxRow(shapeName, pick.BoxMin, pick.BoxMax, mirrorPair.Value.b));
        }
        else
        {
            newRows.Add(AddBoxRow(shapeName, pick.BoxMin, pick.BoxMax, (BoundingBoxCriterion)pick.Criterion));
        }

        // Resolves kv.VertexIndex on each new BB row (via RefreshBoundingBoxMarkers).
        RefreshMeasurementValues();

        // Auto-send the newly-authored rows to the viewer's Picks list so the user sees an
        // orange marker appear at each resolved vertex the moment they confirm the box.
        // The broader "show a marker for every BB entry in the roster" behavior was removed;
        // picks now appear only via explicit user action (this auto-send or Show Picks in Viewer).
        var entries = newRows
            .Where(kv => !string.IsNullOrEmpty(kv.ShapeName) && kv.VertexIndex >= 0)
            .Select(kv => (kv.ShapeName, kv.VertexIndex));
        viewer.BodyShape().ShowKeyVerticesInViewer(entries);
    }

    /// <summary>Reopens a stored BoundingBox row in the viewer's pending-box editor so the
    /// user can refine its AABB/criterion and re-confirm. Called from the SelectedKeyVertex
    /// change handler; no-ops for Explicit rows or when no viewer is attached. Also cancels
    /// any prior edit session (on a different row) so only one box is ever pending.</summary>
    private void SyncPendingBoxEditSessionWithSelection(VM_NamedKeyVertex? kv)
    {
        var viewer = ActiveViewer;
        if (viewer == null) return;

        bool isEditable = kv != null && kv.Strategy == KeyVertexStrategy.BoundingBox;

        if (!isEditable)
        {
            // Selection moved off a BB row: tear down any active edit session. The viewer's
            // HasPendingBox subscription below clears _pendingBoxEditTarget.
            if (_pendingBoxEditTarget != null && viewer.BodyShape().HasPendingBox)
            {
                viewer.BodyShape().CancelPendingBox();
            }
            return;
        }

        // Reopen the row's stored box. The criterion enum is cast from BoundingBoxCriterion
        // (0-9) to BoxCriterionSelection — their numeric ranges are aligned for exactly this
        // reason (see BoxCriterionSelection doc comment).
        _pendingBoxEditTarget = kv;
        var initial = new BodyShapeViewerExtension.KeyVertexBoxPick(
            kv!.ShapeName ?? "",
            new OpenTK.Mathematics.Vector3(kv.BoxMinX, kv.BoxMinY, kv.BoxMinZ),
            new OpenTK.Mathematics.Vector3(kv.BoxMaxX, kv.BoxMaxY, kv.BoxMaxZ),
            (BoxCriterionSelection)(int)kv.Criterion);
        viewer.BodyShape().BeginPendingBox(initial);
    }

    /// <summary>Region analog of <see cref="SyncPendingBoxEditSessionWithSelection"/>: brings the
    /// selected region's stored box up in the pending-box editor so it can be adjusted (and so the
    /// purple preview markers appear). The box is STORED in zeroed space; if the viewer is currently
    /// showing a deformed preset, the box is transformed to deformed coords for display so it hugs the
    /// visible bump the way it did when drawn (the "Show zeroed body" flip then swaps it back). Sets
    /// <see cref="_pendingRegionEditTarget"/> so "Confirm as Region" updates this row rather than
    /// adding a new one. Deselecting tears down any active region edit session.</summary>
    private void SyncRegionBoxEditSessionWithSelection(VM_NamedRegion? region)
    {
        var viewer = ActiveViewer;
        if (viewer == null) return;

        if (region == null || string.IsNullOrEmpty(region.ShapeName))
        {
            // Selection moved off a region: tear down the region edit session if one is active. This is a
            // programmatic cancel (clicking AWAY), NOT the Cancel button, so it must NOT revert the
            // region's committed vertex edits — suppress the revert around it. The HasPendingBox
            // subscription clears _pendingRegionEditTarget + caches.
            if (_pendingRegionEditTarget != null && viewer.BodyShape().HasPendingBox)
            {
                _suppressCancelRevert = true;
                try { viewer.BodyShape().CancelPendingBox(); } finally { _suppressCancelRevert = false; }
            }
            // No region selected → no undo history applies.
            _regionEditHistoryOwner = null;
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
            return;
        }

        var shapeName = region.ShapeName;
        var model = region.DumpToModel();

        // Stored (zeroed-space) box.
        var zeroedBox = new RegionVolumeEvaluator.RegionAabb(
            new OpenTK.Mathematics.Vector3(model.BoxMinX, model.BoxMinY, model.BoxMinZ),
            new OpenTK.Mathematics.Vector3(model.BoxMaxX, model.BoxMaxY, model.BoxMaxZ));

        // Cache the deformed positions now, while the deformed body is loaded, so the flip can convert
        // in both directions later. (When the viewer is already showing zeroed, this is the zeroed set;
        // that's fine — the flip handler re-fetches the right pair each time.)
        int weight = model.DefiningWeight >= 0 ? model.DefiningWeight : (_parent?.PreviewWeight ?? 0);
        var deformed = viewer.GetShapePositions(shapeName);
        var zeroed = viewer.BodyShape().GetZeroedShapePositions(shapeName, weight);
        _pendingRegionDeformedPositions = deformed;
        _pendingRegionSessionPresetLabel = _parent?.SelectedPreset?.AssociatedModel?.Label ?? "";
        _pendingRegionBoxIsZeroed = viewer.BodyShape().PendingBoxShowZeroed;

        // Choose the display box for the body currently shown: if deformed and we can convert, map the
        // stored zeroed box onto the deformed mesh so the wireframe hugs the visible bump.
        var displayBox = zeroedBox;
        if (!viewer.BodyShape().PendingBoxShowZeroed && deformed != null && zeroed != null)
        {
            var conv = RegionVolumeEvaluator.ConvertBoxByVertexSet(zeroed, deformed, zeroedBox);
            if (conv.HasValue) displayBox = conv.Value;
        }

        _pendingRegionEditTarget = region;
        // The stored box is the session's source of truth until the user moves the framed display box.
        _pendingRegionZeroedBox = zeroedBox;
        _pendingRegionSyncedBox = displayBox;
        // Start a fresh edit session: snapshot the baseline (for Cancel-revert) and clear undo/redo.
        BeginRegionEditSession(region);
        // Criterion is irrelevant for regions; pass a default. BeginPendingBox resets ShowZeroed=false,
        // which matches _pendingRegionBoxIsZeroed=false for the deformed display box above.
        var initial = new BodyShapeViewerExtension.KeyVertexBoxPick(
            shapeName, displayBox.Min, displayBox.Max, default);
        viewer.BodyShape().BeginPendingBox(initial);
        _pendingRegionBoxIsZeroed = false; // BeginPendingBox forced ShowZeroed off → deformed display

        // A region authored against the zeroed body reopens on the zeroed body, so its spinners show the
        // stored zeroed coords as typed — editing them on a deformed preset instead would silently convert
        // the typed values and grow the box. The flip handler maps the untouched box straight to the
        // canonical (stored) zeroed box; the viewer restores the preset when the box is confirmed/cancelled.
        if (string.Equals(region.DefiningPresetLabel, ZeroedSlidersDefiningLabel, StringComparison.Ordinal))
            viewer.BodyShape().PendingBoxShowZeroed = true;
    }

    /// <summary>Handles the "Show zeroed body" flip while a REGION box is open: re-expresses the live
    /// pending box from the old body space into the new one (deformed→zeroed or zeroed→deformed) so the
    /// wireframe stays on the same anatomy as the body it's shown against. No-op when no region box is
    /// open (the flip is then just a viewing change for KV authoring / preview). Uses the cached
    /// deformed positions + a fresh zeroed snapshot so <see cref="RegionVolumeEvaluator.ConvertBoxByVertexSet"/>
    /// always has both position sets.</summary>
    private void OnPendingBoxShowZeroedFlipped(bool showZeroed)
    {
        var viewer = ActiveViewer;
        if (viewer == null) return;
        if (_pendingRegionEditTarget == null || !viewer.BodyShape().HasPendingBox) return;
        if (showZeroed == _pendingRegionBoxIsZeroed) return; // already in the requested space

        var shapeName = viewer.BodyShape().PendingBoxShapeName ?? "";
        if (string.IsNullOrEmpty(shapeName)) return;

        int weight = _pendingRegionEditTarget.DefiningWeight >= 0
            ? _pendingRegionEditTarget.DefiningWeight
            : (_parent?.PreviewWeight ?? 0);
        var deformed = _pendingRegionDeformedPositions ?? viewer.GetShapePositions(shapeName);
        var zeroed = viewer.BodyShape().GetZeroedShapePositions(shapeName, weight);
        if (deformed == null || zeroed == null) { _pendingRegionBoxIsZeroed = showZeroed; return; }

        var cur = new RegionVolumeEvaluator.RegionAabb(
            new OpenTK.Mathematics.Vector3(viewer.BodyShape().PendingBoxMinX, viewer.BodyShape().PendingBoxMinY, viewer.BodyShape().PendingBoxMinZ),
            new OpenTK.Mathematics.Vector3(viewer.BodyShape().PendingBoxMaxX, viewer.BodyShape().PendingBoxMaxY, viewer.BodyShape().PendingBoxMaxZ));

        // Re-express from the canonical zeroed box, never by converting the displayed box back and forth:
        // the conversion is not an exact inverse, so a deformed→zeroed→deformed round trip re-captured a
        // slightly larger vertex set and the box grew on every flip. Only a box the user actually moved is
        // converted (once); an untouched box maps straight back to the canonical one.
        var zeroedBox = ResolvePendingRegionZeroedBox(viewer, shapeName, weight, cur, _pendingRegionBoxIsZeroed);
        if (!zeroedBox.HasValue) { _pendingRegionBoxIsZeroed = showZeroed; return; }

        // showZeroed: show the zeroed box itself. !showZeroed: map it onto the deformed mesh (deterministic
        // from the canonical box, so repeated flips always land on the same display box).
        var display = showZeroed
            ? zeroedBox.Value
            : RegionVolumeEvaluator.ConvertBoxByVertexSet(zeroed, deformed, zeroedBox.Value) ?? cur;

        // Commit the session state BEFORE moving the coords: SetPendingBoxCoords fires the live-preview
        // subscription, which must see the new space + synced box to resolve to the canonical box.
        _pendingRegionZeroedBox = zeroedBox.Value;
        _pendingRegionSyncedBox = display;
        _pendingRegionBoxIsZeroed = showZeroed;
        viewer.BodyShape().SetPendingBoxCoords(display.Min, display.Max);
    }

    /// <summary>The zeroed-space box that <paramref name="current"/> (pending-box coords, in zeroed space when
    /// <paramref name="currentIsZeroed"/>, else deformed) stands for. While the box is untouched since the
    /// region edit session last synced it, returns the session's canonical zeroed box verbatim; otherwise
    /// converts the moved box once, against the framing-time deformed mesh so a mid-edit preset/weight
    /// change doesn't shift it. Shared by the zeroed-body flip, the live overlay preview and Confirm so all
    /// three agree on what the box means. Null when a conversion is needed but has no data (no sliders-0
    /// snapshot, or the box captures no vertices).</summary>
    private RegionVolumeEvaluator.RegionAabb? ResolvePendingRegionZeroedBox(VM_CharacterViewer viewer, string shapeName, int weight,
        RegionVolumeEvaluator.RegionAabb current, bool currentIsZeroed)
    {
        if (_pendingRegionZeroedBox.HasValue && _pendingRegionSyncedBox.HasValue
            && BoxApproxEqual(current.Min, current.Max, _pendingRegionSyncedBox.Value, 1e-3f))
            return _pendingRegionZeroedBox.Value;
        if (currentIsZeroed) return current;

        var deformed = _pendingRegionDeformedPositions ?? viewer.GetShapePositions(shapeName);
        var zeroed = viewer.BodyShape().GetZeroedShapePositions(shapeName, weight);
        if (deformed == null || zeroed == null) return null;
        return RegionVolumeEvaluator.ConvertBoxByVertexSet(deformed, zeroed, current);
    }

    private static void UpdateBoxRow(
        VM_NamedKeyVertex row,
        string shapeName,
        OpenTK.Mathematics.Vector3 boxMin,
        OpenTK.Mathematics.Vector3 boxMax,
        BoundingBoxCriterion criterion)
    {
        row.ShapeName = shapeName;
        row.Strategy = KeyVertexStrategy.BoundingBox;
        row.BoxMinX = boxMin.X; row.BoxMinY = boxMin.Y; row.BoxMinZ = boxMin.Z;
        row.BoxMaxX = boxMax.X; row.BoxMaxY = boxMax.Y; row.BoxMaxZ = boxMax.Z;
        row.Criterion = criterion;
    }

    /// <summary>Region analog of <see cref="OnBoxPickedFromViewer"/>: a "Confirm as Region" press
    /// becomes a new <see cref="VM_NamedRegion"/> row. Regions have no criterion and no mirror/pair
    /// expansion. The box was drawn against the currently-loaded (deformed) preset, but a region's
    /// box must be stored in sliders-0 space so its baked patch tracks every preset — so we convert:
    /// capture which vertices fall in the drawn box on the deformed mesh, then store the AABB that
    /// bounds those same vertices on the zeroed mesh (at the authoring weight). Falls back to the
    /// raw box if the zeroed snapshot isn't available (unskinned / non-body shape). Also records the
    /// defining preset + weight for re-editing.</summary>
    public void OnRegionBoxPickedFromViewer(VM_CharacterViewer viewer, BodyShapeViewerExtension.KeyVertexBoxPick pick)
    {
        ActiveViewer = viewer;
        _regionPickFiredThisSession = true; // a confirm happened → the pending teardown is not a Cancel

        var shapeName = pick.ShapeName ?? "";
        var boxMin = pick.BoxMin;
        var boxMax = pick.BoxMax;
        var sessionRegion = _pendingRegionEditTarget;
        // The box must convert against the SAME (deformed mesh, weight) it was framed on. For an active
        // edit session that is the session-start snapshot, NOT the live body — otherwise changing the
        // preset (or weight) after framing the box re-converts it against a different mesh, capturing the
        // wrong vertices and producing a corrupt "Bad box". Use the region's resolve weight too, matching
        // how the session cache + GetOrResolveRegion read the zeroed mesh.
        int weight = (sessionRegion?.DefiningWeight ?? -1) >= 0
            ? sessionRegion!.DefiningWeight
            : (_parent?.PreviewWeight ?? 0);

        // If this is an edit session and the user never TOUCHED the box since the session last synced it
        // (opened it, or re-expressed it on a zeroed-body flip), keep the session's canonical zeroed box —
        // the region's STORED box unless the user moved it — verbatim; don't re-convert. Re-converting
        // (especially after a mid-edit preset or weight change, which is NOT re-framed onto the pending box)
        // would capture the wrong vertices and corrupt it ("Bad box"), and after a flip it would grow it.
        // Keeping the stored box also correctly leaves "Defined On" unchanged.
        bool boxUntouched = sessionRegion != null && Regions.Contains(sessionRegion)
            && _pendingRegionZeroedBox.HasValue && _pendingRegionSyncedBox.HasValue
            && BoxApproxEqual(pick.BoxMin, pick.BoxMax, _pendingRegionSyncedBox.Value, 1e-3f);

        bool alreadyZeroed = viewer.BodyShape().PendingBoxShowZeroed;
        if (boxUntouched)
        {
            boxMin = _pendingRegionZeroedBox!.Value.Min;
            boxMax = _pendingRegionZeroedBox.Value.Max;
        }
        else if (!alreadyZeroed)
        {
            // Framing-time deformed mesh (cached when the session began) so a mid-edit preset/weight
            // change doesn't shift the conversion; fall back to the live body for a fresh draw.
            var deformed = _pendingRegionDeformedPositions ?? viewer.GetShapePositions(shapeName);
            var zeroed = viewer.BodyShape().GetZeroedShapePositions(shapeName, weight);
            if (deformed != null && zeroed != null)
            {
                var converted = RegionVolumeEvaluator.ConvertBoxByVertexSet(
                    deformed, zeroed, new RegionVolumeEvaluator.RegionAabb(boxMin, boxMax));
                if (converted.HasValue) { boxMin = converted.Value.Min; boxMax = converted.Value.Max; }
                else
                    _parent?.Logger?.LogMessage("RegionVolume: drawn box contained no vertices on the zeroed mesh; "
                        + "storing the raw box (it may not track across presets). Re-draw around the feature.");
            }
            else
            {
                _parent?.Logger?.LogMessage($"RegionVolume: no sliders-0 snapshot available for shape '{shapeName}' "
                    + "(unskinned or non-body); storing the box as-drawn. It will track only the authoring preset.");
            }
        }

        var editTarget = _pendingRegionEditTarget;
        // Guard against the row being deleted mid-edit.
        if (editTarget != null && !Regions.Contains(editTarget)) editTarget = null;
        // "Duplicate as Region" forks to a new row even mid-edit. The source is the region whose box-edit
        // session is active (NOT just any selected row), so a fresh draw doesn't accidentally clone an
        // unrelated selection.
        VM_NamedRegion? duplicateSource = pick.IsDuplicate ? editTarget : null;
        if (pick.IsDuplicate) editTarget = null;

        // "Defined On" = the body the box was actually framed against: the zeroed body when "Show zeroed
        // body" was on (the coords were taken as-is), else the preset whose mesh the deformed→zeroed
        // conversion used — the session-start preset for an edit session (the conversion reads the
        // framing-time mesh, not the live one), the loaded preset for a fresh draw.
        string definingLabel = alreadyZeroed
            ? ZeroedSlidersDefiningLabel
            : (sessionRegion != null && _pendingRegionSessionPresetLabel != null
                ? _pendingRegionSessionPresetLabel
                : _parent?.SelectedPreset?.AssociatedModel?.Label ?? "");

        VM_NamedRegion target;
        if (editTarget != null)
        {
            // Update the existing region's box in place; keep its name / caps / mode. The defining preset
            // follows the box: an untouched box keeps it, a moved box records where it was re-framed.
            editTarget.ShapeName = shapeName;
            editTarget.BoxMinX = boxMin.X; editTarget.BoxMinY = boxMin.Y; editTarget.BoxMinZ = boxMin.Z;
            editTarget.BoxMaxX = boxMax.X; editTarget.BoxMaxY = boxMax.Y; editTarget.BoxMaxZ = boxMax.Z;
            if (!boxUntouched) editTarget.DefiningPresetLabel = definingLabel;
            target = editTarget;
            _pendingRegionEditTarget = null;
        }
        else if (duplicateSource != null)
        {
            // Duplicate an existing region: make an EXACT deep copy (box, rotation, cap, expected caps,
            // defining preset, and curated vertex edits) from its stored zeroed data. This bypasses the
            // pending box entirely — that box was round-tripped zeroed→deformed for display, and feeding
            // it back through ConvertBoxByVertexSet (deformed→zeroed) would expand it (the conversion
            // isn't an exact inverse), catching extra periphery vertices. Copying the source's stored box
            // makes the fork identical, with no drift.
            target = DuplicateRegionRow(duplicateSource);
        }
        else
        {
            // Fresh draw (or duplicate with no active region session): create a region from the drawn box.
            target = AddRegionRow(shapeName, boxMin, boxMax, definingLabel, weight);
        }

        // For a fresh draw / in-place box edit, select the (new/updated) row. For a DUPLICATE, leave the
        // selection on the original so its box-edit session (and the pending box) stay anchored and
        // repeated duplicates are identical copies.
        if (!pick.IsDuplicate) SelectedRegion = target;
        // Resolve the (new/updated) row's box against the zeroed mesh so its Status badge + overlay
        // populate immediately (RefreshMeasurementValues runs RecomputeRegionResolutionStates at its tail).
        RefreshMeasurementValues();
        RefreshRegionOverlay();
    }

    // ─────────────── Region vertex-edit undo/redo + Cancel-revert ───────────────
    // Each vertex-edit ACTION (one click, or one lasso of many vertices = a single action) snapshots the
    // region's edit list so it can be undone/redone, capped at the last RegionEditHistoryCap actions. The
    // history is per-region: it's cleared when the selected region changes (a fresh editing session). A
    // separate session BASELINE is captured when a region's box-edit session begins, so the pending-box
    // "Cancel" reverts every vertex edit made since you (re-)selected the region — while clicking AWAY to
    // another row keeps your edits (they're committed live).

    private const int RegionEditHistoryCap = 50;
    private readonly List<List<RegionVertexEdit>> _regionEditUndo = new();
    private readonly List<List<RegionVertexEdit>> _regionEditRedo = new();
    private VM_NamedRegion? _regionEditHistoryOwner;

    /// <summary>Vertex edits at the start of the current box-edit session, restored by "Cancel".</summary>
    private List<RegionVertexEdit>? _regionSessionBaseline;
    private VM_NamedRegion? _regionSessionBaselineRegion;
    /// <summary>Set when a box pick (region or key-vertex) is confirmed, so the HasPendingBox→false
    /// handler can tell a real Cancel (no pick) from a confirm.</summary>
    private bool _regionPickFiredThisSession;
    /// <summary>Set while the editor itself programmatically cancels the pending box (selection moved
    /// off a region) so that path doesn't revert the just-committed edits like the Cancel button does.</summary>
    private bool _suppressCancelRevert;

    public RelayCommand UndoRegionEditCommand { get; }
    public RelayCommand RedoRegionEditCommand { get; }

    /// <summary>True when there's an undoable vertex-edit action for the selected region.</summary>
    public bool CanUndoRegionEdit =>
        SelectedRegion != null && ReferenceEquals(_regionEditHistoryOwner, SelectedRegion) && _regionEditUndo.Count > 0;
    public bool CanRedoRegionEdit =>
        SelectedRegion != null && ReferenceEquals(_regionEditHistoryOwner, SelectedRegion) && _regionEditRedo.Count > 0;

    private static List<RegionVertexEdit> SnapshotEdits(VM_NamedRegion region) =>
        region.VertexEdits.Where(e => e != null)
            .Select(e => new RegionVertexEdit { X = e.X, Y = e.Y, Z = e.Z, Additive = e.Additive, IndexHint = e.IndexHint })
            .ToList();

    /// <summary>Pushes <paramref name="beforeState"/> (the edit list prior to an action) onto the undo
    /// stack for <paramref name="region"/>, resetting the history if it belonged to a different region,
    /// capping its depth, and clearing the redo stack (a new action invalidates the redo branch).</summary>
    private void PushRegionEditUndo(VM_NamedRegion region, List<RegionVertexEdit> beforeState)
    {
        if (!ReferenceEquals(_regionEditHistoryOwner, region))
        {
            _regionEditUndo.Clear();
            _regionEditHistoryOwner = region;
        }
        _regionEditUndo.Add(beforeState);
        if (_regionEditUndo.Count > RegionEditHistoryCap) _regionEditUndo.RemoveAt(0);
        _regionEditRedo.Clear();
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
    }

    /// <summary>Replaces a region's vertex edits with <paramref name="snapshot"/> and refreshes its
    /// volume + overlay (used by undo/redo and Cancel-revert).</summary>
    private void ApplyRegionEditSnapshot(VM_NamedRegion region, List<RegionVertexEdit>? snapshot)
    {
        region.VertexEdits.Clear();
        if (snapshot != null)
            foreach (var e in snapshot)
                region.VertexEdits.Add(new RegionVertexEdit { X = e.X, Y = e.Y, Z = e.Z, Additive = e.Additive, IndexHint = e.IndexHint });
        region.EditedVertexCount = region.VertexEdits.Count;
        InvalidateResolvedRegion(region.Name);
        RefreshMeasurementValues();
        if (ReferenceEquals(region, SelectedRegion)) RefreshRegionOverlay();
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
    }

    public void UndoRegionEdit()
    {
        var region = SelectedRegion;
        if (region == null || !ReferenceEquals(_regionEditHistoryOwner, region) || _regionEditUndo.Count == 0) return;
        _regionEditRedo.Add(SnapshotEdits(region));                 // current state → redo
        var prev = _regionEditUndo[^1];
        _regionEditUndo.RemoveAt(_regionEditUndo.Count - 1);
        ApplyRegionEditSnapshot(region, prev);
    }

    public void RedoRegionEdit()
    {
        var region = SelectedRegion;
        if (region == null || !ReferenceEquals(_regionEditHistoryOwner, region) || _regionEditRedo.Count == 0) return;
        _regionEditUndo.Add(SnapshotEdits(region));                 // current state → undo
        var next = _regionEditRedo[^1];
        _regionEditRedo.RemoveAt(_regionEditRedo.Count - 1);
        ApplyRegionEditSnapshot(region, next);
    }

    /// <summary>Captures the per-region undo baseline when a box-edit session begins (the region is
    /// (re-)selected), and clears the action history so undo/redo is scoped to this session.</summary>
    private void BeginRegionEditSession(VM_NamedRegion region)
    {
        _regionSessionBaseline = SnapshotEdits(region);
        _regionSessionBaselineRegion = region;
        _regionPickFiredThisSession = false;
        _regionEditUndo.Clear();
        _regionEditRedo.Clear();
        _regionEditHistoryOwner = region;
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
    }

    /// <summary>Applies a viewer vertex-edit pick (one click or a rubber-band of vertices, Add or
    /// Remove) to the <see cref="SelectedRegion"/>'s curated edit set, then invalidates that region's
    /// resolve cache and refreshes its volume + overlay. Each edit is stored in zeroed space and only
    /// when it actually changes membership: Add stores a force-in edit only for a vertex the box does
    /// <i>not</i> already contain (and clears any stale opposite edit there); Remove stores a force-out
    /// edit only for a vertex the box <i>does</i> contain. So a region whose edits exactly match its box
    /// keeps an empty edit list and stays on the smooth box path — only genuine deviations switch it to
    /// the induced path.</summary>
    public void OnRegionVertexEditFromViewer(VM_CharacterViewer viewer, BodyShapeViewerExtension.RegionVertexEditPick pick)
    {
        ActiveViewer = viewer;

        var region = SelectedRegion;
        if (region == null)
        {
            _parent?.Logger?.LogMessage("RegionVolume vertex edit: no region selected. Select a region row first, then add/remove vertices.");
            return;
        }
        if (pick.Count == 0) return;
        if (!string.Equals(region.ShapeName ?? "", pick.ShapeName ?? "", StringComparison.OrdinalIgnoreCase))
        {
            _parent?.Logger?.LogMessage($"RegionVolume vertex edit: picked shape '{pick.ShapeName}' differs from the selected region's shape '{region.ShapeName}'. Ignored.");
            return;
        }

        var box = new RegionVolumeEvaluator.RegionAabb(
            new OpenTK.Mathematics.Vector3(region.BoxMinX, region.BoxMinY, region.BoxMinZ),
            new OpenTK.Mathematics.Vector3(region.BoxMaxX, region.BoxMaxY, region.BoxMaxZ));
        var rot = new RegionVolumeEvaluator.BoxRotation(region.RotX, region.RotY, region.RotZ);
        const float eps = RegionVolumeEvaluator.DefaultVertexEditMatchEps;
        float epsSq = eps * eps;

        // The sliders-0 mesh lerps with NPC weight, so an edit must be stored in the SAME weight's
        // zeroed space that the resolve/overlay matches against (vertex indices are weight-independent,
        // but the stored position → index re-match isn't). The pick's positions came from the viewer's
        // display weight; re-look the vertex up at the region's resolve weight instead, so store-weight
        // and match-weight agree regardless of which weight the body is currently shown at.
        int regionWeight = region.DefiningWeight >= 0 ? region.DefiningWeight : (_parent?.PreviewWeight ?? 0);
        var zeroedAtWeight = viewer.BodyShape().GetZeroedShapePositions(region.ShapeName, regionWeight);

        static float SqDist(RegionVertexEdit e, OpenTK.Mathematics.Vector3 p)
        {
            float dx = e.X - p.X, dy = e.Y - p.Y, dz = e.Z - p.Z;
            return dx * dx + dy * dy + dz * dz;
        }

        // Snapshot the edit list BEFORE this action (one click or one lasso = a single undoable action).
        var beforeEdits = SnapshotEdits(region);

        int changed = 0;
        for (int i = 0; i < pick.Count; i++)
        {
            int hint = (i < pick.VertexIndices.Count) ? pick.VertexIndices[i] : -1;
            // Prefer the region-weight zeroed position (consistent with resolve); fall back to the pick's
            // own zeroed position only when the snapshot or index is unavailable.
            var p = (zeroedAtWeight != null && hint >= 0 && hint < zeroedAtWeight.Length)
                ? zeroedAtWeight[hint]
                : pick.ZeroedPositions[i];
            bool inBox = RegionVolumeEvaluator.BoxContainsRotated(box, rot, p, eps);

            // Drop any existing edit at this position (it either becomes redundant or gets replaced).
            int existing = region.VertexEdits.FindIndex(e => e != null && SqDist(e, p) <= epsSq);
            if (existing >= 0) { region.VertexEdits.RemoveAt(existing); changed++; }

            // Store an edit only when it deviates from the box: Add a vertex the box misses, or Remove
            // one the box contains. (Add-in-box / Remove-out-of-box are already satisfied by the box.)
            if (pick.Additive && !inBox)
            {
                region.VertexEdits.Add(new RegionVertexEdit { X = p.X, Y = p.Y, Z = p.Z, Additive = true, IndexHint = hint });
                changed++;
            }
            else if (!pick.Additive && inBox)
            {
                region.VertexEdits.Add(new RegionVertexEdit { X = p.X, Y = p.Y, Z = p.Z, Additive = false, IndexHint = hint });
                changed++;
            }
        }
        if (changed == 0) return;

        PushRegionEditUndo(region, beforeEdits);
        region.EditedVertexCount = region.VertexEdits.Count;
        InvalidateResolvedRegion(region.Name);
        RefreshMeasurementValues();
        RefreshRegionOverlay();
    }

    /// <summary>Clears all curated vertex edits on <paramref name="region"/> (reverts it to the plain
    /// box / smooth-clip path) and refreshes. Bound to the "Clear edits" affordance. Undoable.</summary>
    public void ClearRegionVertexEdits(VM_NamedRegion? region)
    {
        if (region == null || region.VertexEdits.Count == 0) return;
        PushRegionEditUndo(region, SnapshotEdits(region));
        region.VertexEdits.Clear();
        region.EditedVertexCount = 0;
        InvalidateResolvedRegion(region.Name);
        RefreshMeasurementValues();
        if (ReferenceEquals(region, SelectedRegion)) RefreshRegionOverlay();
    }

    /// <summary>Component-wise approximate equality of a (min,max) box against a <see cref="RegionVolumeEvaluator.RegionAabb"/>.</summary>
    private static bool BoxApproxEqual(OpenTK.Mathematics.Vector3 min, OpenTK.Mathematics.Vector3 max, RegionVolumeEvaluator.RegionAabb other, float eps)
        => System.MathF.Abs(min.X - other.Min.X) <= eps && System.MathF.Abs(min.Y - other.Min.Y) <= eps && System.MathF.Abs(min.Z - other.Min.Z) <= eps
        && System.MathF.Abs(max.X - other.Max.X) <= eps && System.MathF.Abs(max.Y - other.Max.Y) <= eps && System.MathF.Abs(max.Z - other.Max.Z) <= eps;

    /// <summary>Creates an exact copy of <paramref name="source"/> (box, rotation, cap mode, expected
    /// caps, defining preset, and curated vertex edits) as a new row with a unique name. Uses the
    /// source's stored zeroed data directly — no pending-box round-trip — so duplicating never drifts
    /// the box or re-selects extra vertices. <see cref="VM_NamedRegion"/>'s ctor deep-copies the model
    /// (including the edit list).</summary>
    private VM_NamedRegion DuplicateRegionRow(VM_NamedRegion source)
    {
        var model = source.DumpToModel();
        model.Name = NextDefaultName("Region", Regions.Select(r => r.Name));
        var vm = new VM_NamedRegion(model, this);
        Regions.Add(vm);
        return vm;
    }

    /// <summary>"Defined On" label recorded for a region box framed against the zeroed (sliders-0) body
    /// via "Show zeroed body", rather than against a preset. Parenthesized so it can't be mistaken for a
    /// real BodySlide preset name.</summary>
    public const string ZeroedSlidersDefiningLabel = "(Zeroed Sliders)";

    private VM_NamedRegion AddRegionRow(
        string shapeName,
        OpenTK.Mathematics.Vector3 boxMin,
        OpenTK.Mathematics.Vector3 boxMax,
        string definingPresetLabel = "",
        int definingWeight = -1)
    {
        var model = new NamedRegion
        {
            Name = NextDefaultName("Region", Regions.Select(r => r.Name)),
            ShapeName = shapeName,
            BoxMinX = boxMin.X, BoxMinY = boxMin.Y, BoxMinZ = boxMin.Z,
            BoxMaxX = boxMax.X, BoxMaxY = boxMax.Y, BoxMaxZ = boxMax.Z,
            ExpectedCapCount = null,
            DefiningPresetLabel = definingPresetLabel ?? "",
            DefiningWeight = definingWeight,
        };
        var vm = new VM_NamedRegion(model, this);
        Regions.Add(vm);
        return vm;
    }

    // ─────────────── Session ResolvedRegion cache ───────────────
    // The expensive box→patch clip + boundary-loop extraction runs ONCE per region per body
    // topology, against the topology-stable sliders-0 mesh. The baked ResolvedRegion holds a vertex
    // SET (barycentric refs); the overlay, live readout, and resolution badges all EVALUATE that set
    // against the current deformed positions (ComputeVolume / Vertices[i].Evaluate) rather than
    // re-clipping the box every refresh. This is what makes a region track across presets — the box
    // is fixed in zeroed space, so re-clipping it against a different deformed preset (the old bug)
    // produced a different, often non-watertight patch and the dreaded "Bad box" on preset switch.

    /// <summary>Cached baked regions for this session, keyed by region name. Each entry is tagged
    /// with the body-mesh hash + region fingerprint it was resolved under so a body-mod swap or a
    /// box edit invalidates only the affected entries.</summary>
    private readonly Dictionary<string, (string MeshHash, string Fp, RegionVolumeEvaluator.ResolvedRegion Region)> _resolvedRegionCache
        = new(StringComparer.Ordinal);

    /// <summary>Compact fingerprint of a region's resolve inputs (shape + box + expected caps). When
    /// this changes (box edited), the cached ResolvedRegion is stale and gets re-resolved.</summary>
    private static string RegionResolveFingerprint(NamedRegion r)
    {
        var baseFp = $"{r.ShapeName}|{r.BoxMinX},{r.BoxMinY},{r.BoxMinZ}-{r.BoxMaxX},{r.BoxMaxY},{r.BoxMaxZ}|cc={(r.ExpectedCapCount?.ToString() ?? "-")}|cm={(int)r.CapMode}|rot={r.RotX},{r.RotY},{r.RotZ}";
        if (r.VertexEdits == null || r.VertexEdits.Count == 0) return baseFp; // box-only → unchanged fingerprint
        // Curated edits change the resolved patch, so they must invalidate the session cache. Quantized
        // + order-independent, mirroring MeasurementCacheStore.AppendRegion's disk fingerprint.
        var tokens = r.VertexEdits
            .Where(e => e != null)
            .Select(e => $"{(e.Additive ? '+' : '-')}{(long)System.Math.Round(e.X * 1e4f)},{(long)System.Math.Round(e.Y * 1e4f)},{(long)System.Math.Round(e.Z * 1e4f)}")
            .OrderBy(s => s, System.StringComparer.Ordinal);
        return baseFp + "|ve=[" + string.Join(";", tokens) + "]";
    }

    /// <summary>Returns the baked <see cref="RegionVolumeEvaluator.ResolvedRegion"/> for
    /// <paramref name="model"/>, resolving it once against the viewer's <b>sliders-0</b> mesh (at the
    /// region's defining weight, or the current preview weight) and caching it for the session.
    /// Re-resolves when the body topology or the region's box changed since the cache entry was made.
    /// Returns null when the viewer has no zeroed geometry for the shape. This is the single funnel
    /// every region consumer (overlay, live readout, resolution badge) goes through.</summary>
    private RegionVolumeEvaluator.ResolvedRegion? GetOrResolveRegion(VM_CharacterViewer viewer, NamedRegion model)
    {
        if (viewer == null || model == null || string.IsNullOrEmpty(model.Name)) return null;

        var meshHash = MeasurementCacheStore.ComputeBodyMeshHash(viewer.GetCurrentShapeVertexCounts());
        var fp = RegionResolveFingerprint(model);

        if (_resolvedRegionCache.TryGetValue(model.Name, out var entry)
            && entry.MeshHash == meshHash && entry.Fp == fp)
        {
            return entry.Region;
        }

        // Resolve against the sliders-0 reference (topology-stable), at the region's defining weight
        // when known so the one-time clip matches what the author saw, else the current preview weight.
        int weight = model.DefiningWeight >= 0 ? model.DefiningWeight : (_parent?.PreviewWeight ?? 0);
        var resolved = RegionVolumeEvaluator.ResolveRegions(
            new[] { model },
            shape => viewer.BodyShape().GetZeroedShapePositions(shape, weight),
            shape => viewer.GetShapeIndices(shape),
            logMisses: msg => _parent?.Logger?.LogMessage(msg));
        if (!resolved.TryGetValue(model.Name, out var rr) || rr == null) return null;

        _resolvedRegionCache[model.Name] = (meshHash, fp, rr);
        return rr;
    }

    /// <summary>Drops a region's cached baked resolution (call after a box edit or a delete). Pass
    /// null to clear the whole cache (profile switch / mesh reload).</summary>
    private void InvalidateResolvedRegion(string? regionName)
    {
        if (regionName == null) _resolvedRegionCache.Clear();
        else _resolvedRegionCache.Remove(regionName);
    }

    /// <summary>Currently-selected region row (Regions grid SelectedItem). Setting it refreshes the
    /// viewer's cap-loop overlay to that region's resolved boundary loops (or clears it on deselect),
    /// via the PropertyChanged handler wired in the ctor.</summary>
    public VM_NamedRegion? SelectedRegion { get; set; }

    /// <summary>Pushes the <see cref="SelectedRegion"/>'s baked cap-loop geometry to the viewer
    /// overlay: marker spheres at the loop vertices + edges along each loop. The region is resolved
    /// once against the sliders-0 mesh (cached via <see cref="GetOrResolveRegion"/>); the baked loop
    /// vertices are then <b>evaluated against the current deformed positions</b>, so the overlay
    /// tracks every preset/weight without re-clipping the box. Clears the overlay when no region is
    /// selected, no viewer, no live geometry, or the box doesn't resolve to a valid patch.</summary>
    public void RefreshRegionOverlay()
    {
        using var perf = UiPerfTrace.Measure("RefreshRegionOverlay");
        var viewer = ActiveViewer;
        if (viewer == null) return;

        var region = SelectedRegion;
        if (region == null)
        {
            viewer.BodyShape().ClearRegionOverlay();
            viewer.BodyShape().SetPreviewPickMarkers(null); // drop any lingering vertex-edit markers on deselect
            return;
        }

        // While this region's box is open in the pending-box editor, show the box being EDITED (what
        // Confirm will store), not the region's saved box. Otherwise every other repaint trigger — the
        // End-Cap/Solid view-mode switch, a preset/weight change, a vertex edit — silently swapped the live
        // preview for the stale saved region while the box panel still showed the edited coords.
        if (ReferenceEquals(_pendingRegionEditTarget, region) && viewer.BodyShape().HasPendingBox)
        {
            RefreshSelectedRegionFromPendingBox(viewer);
            return;
        }

        var model = region.DumpToModel();
        if (string.IsNullOrEmpty(model.Name) || string.IsNullOrEmpty(model.ShapeName))
        {
            viewer.BodyShape().ClearRegionOverlay();
            return;
        }

        // Live deformed positions of the region's shape — what the baked vertex set is evaluated
        // against so the loops follow the current preset.
        var deformed = viewer.GetShapePositions(model.ShapeName);
        if (deformed == null || deformed.Length == 0)
        {
            viewer.BodyShape().ClearRegionOverlay();
            return;
        }

        var matched = MatchRegionEditsForOverlay(viewer, model);
        var rr = GetOrResolveRegion(viewer, model);
        if (rr == null || !rr.IsValid)
        {
            ShowUnresolvedRegionOverlay(viewer, model.ShapeName, deformed, matched);
            return;
        }

        PushRegionOverlay(viewer, rr, deformed, matched);
    }

    /// <summary>Overlay for a selected region that doesn't resolve: clears the patch but still shows the
    /// curated edit nodes (red removed / green added crosses) so the user can see and fix a bad edited
    /// region. Shared by the saved-region and live pending-box overlay paths.</summary>
    private void ShowUnresolvedRegionOverlay(VM_CharacterViewer viewer, string shapeName,
        OpenTK.Mathematics.Vector3[] deformed, RegionVolumeEvaluator.MatchedEdits? matched)
    {
        viewer.BodyShape().ClearRegionOverlay();
        if (matched != null && !matched.IsEmpty)
            viewer.BodyShape().SetRegionWireColored(BuildEditNodeCrosses(null, deformed, matched, EstimateShapeEdgeLength(viewer, shapeName, deformed) * 0.6f));
        else
            viewer.BodyShape().SetRegionWireColored(null);
        viewer.BodyShape().SetPreviewPickMarkers(null);
    }

    /// <summary>Rough mean triangle-edge length of a shape's current mesh, for sizing edit-node glyphs
    /// when no resolved patch is available (invalid region). Samples the first <paramref name="sampleTris"/>
    /// triangles; returns 0 when the shape has no geometry.</summary>
    private static float EstimateShapeEdgeLength(VM_CharacterViewer viewer, string shapeName, OpenTK.Mathematics.Vector3[] pos, int sampleTris = 300)
    {
        var idx = viewer.GetShapeIndices(shapeName);
        if (idx == null || idx.Length < 3 || pos == null || pos.Length == 0) return 0f;
        double sum = 0; int cnt = 0;
        for (int t = 0; t + 2 < idx.Length && cnt < sampleTris * 3; t += 3)
        {
            int a = idx[t], b = idx[t + 1], c = idx[t + 2];
            if (a >= pos.Length || b >= pos.Length || c >= pos.Length) continue;
            sum += (pos[a] - pos[b]).Length; sum += (pos[b] - pos[c]).Length; sum += (pos[c] - pos[a]).Length;
            cnt += 3;
        }
        return cnt > 0 ? (float)(sum / cnt) : 0f;
    }

    /// <summary>Pushes a resolved region's overlay to the viewer in the current
    /// <see cref="RegionViewMode"/>, evaluating the baked geometry against <paramref name="deformed"/>
    /// (the body the overlay should sit on). End-Cap: cyan cap-loop contour. Solid: magenta filled
    /// surface + thin cyan wireframe. Shared by the static select path (<see cref="RefreshRegionOverlay"/>)
    /// and the live box-edit preview (<see cref="RefreshSelectedRegionFromPendingBox"/>).</summary>
    // Curated-edit overlay colors. Untouched patch edges stay cyan; added vertices + the half of each
    // incident edge nearest them go green; removed (and isolated added) vertices get small node crosses.
    private static readonly OpenTK.Mathematics.Vector3 RegionWireCyan = new(0.20f, 0.90f, 1.0f);
    private static readonly OpenTK.Mathematics.Vector3 RegionEditGreen = new(0.25f, 1.0f, 0.30f);
    private static readonly OpenTK.Mathematics.Vector3 RegionEditRed = new(1.0f, 0.28f, 0.28f);

    private void PushRegionOverlay(VM_CharacterViewer viewer, RegionVolumeEvaluator.ResolvedRegion rr,
        OpenTK.Mathematics.Vector3[] deformed, RegionVolumeEvaluator.MatchedEdits? edits)
    {
        var cyan = RegionWireCyan;
        bool hasEdits = edits != null && !edits.IsEmpty;

        // Build the per-loop EDGES for the overlay, drawn in the region's cap mode so the contour
        // matches the measured volume: FlatPlane projects the ring onto the flat cut plane (a clean
        // "salami cut"), AnatomicalFan shows the true deformed ring.
        var edges = new List<(OpenTK.Mathematics.Vector3 A, OpenTK.Mathematics.Vector3 B)>();
        for (int li = 0; li < rr.CapLoops.Length; li++)
        {
            var ring = RegionVolumeEvaluator.GetCapLoopOverlayPoints(rr, li, deformed, rr.CapMode);
            int m = ring.Count;
            if (m < 2) continue;
            for (int k = 0; k < m; k++)
                edges.Add((ring[k], ring[(k + 1) % m]));
        }

        if (RegionViewMode == RegionViewModeKind.Solid)
        {
            // Solid mode: magenta filled surface (patch + caps) drawn through the body, with a THIN
            // wireframe of the patch triangle edges over it. Unedited regions keep the original
            // single-color cyan wire; edited ones get the per-segment-colored edit wire (green added
            // half-edges + red removed-node crosses) instead.
            var solid = RegionVolumeEvaluator.BuildSolidSurface(rr, deformed, rr.CapMode);
            if (hasEdits)
            {
                viewer.BodyShape().SetRegionSolid(solid, null);                                   // faces only
                viewer.BodyShape().SetRegionWireColored(BuildColoredEditWire(rr, deformed, edits!)); // colored wire + node crosses
            }
            else
            {
                var wire = RegionVolumeEvaluator.BuildSolidWireframe(rr, deformed);
                viewer.BodyShape().SetRegionSolid(solid, wire, cyan);                             // original behavior
            }
            // Clear the cap-loop contour/markers channel — the wireframe replaces it in Solid mode.
            viewer.BodyShape().SetRegionOverlay(null, null, cyan);
        }
        else
        {
            // End-Cap mode (default): the clean cyan contour. When edited, add the green/red node
            // crosses so the curated vertices are still visible without cluttering the contour.
            viewer.BodyShape().SetRegionSolid(null);
            viewer.BodyShape().SetRegionOverlay(null, edges, cyan);
            viewer.BodyShape().SetRegionWireColored(hasEdits ? BuildEditNodeCrosses(rr, deformed, edits!, null) : null);
        }

        // The colored wire / crosses replace the old preview-sphere markers — make sure none linger.
        viewer.BodyShape().SetPreviewPickMarkers(null);
    }

    /// <summary>Colored Solid-mode wireframe for an edited region: each patch edge is cyan, except the
    /// half nearest a curated <i>added</i> vertex, which is green (a whole edge between two added
    /// vertices is fully green). Removed vertices — which have no edges, having been carved out — and
    /// isolated added vertices (no triangle formed yet) get small node crosses (red / green) sized to
    /// the local mesh.</summary>
    private List<(OpenTK.Mathematics.Vector3 A, OpenTK.Mathematics.Vector3 B, OpenTK.Mathematics.Vector3 Color)> BuildColoredEditWire(
        RegionVolumeEvaluator.ResolvedRegion rr, OpenTK.Mathematics.Vector3[] deformed, RegionVolumeEvaluator.MatchedEdits edits)
    {
        var segs = new List<(OpenTK.Mathematics.Vector3, OpenTK.Mathematics.Vector3, OpenTK.Mathematics.Vector3)>();
        var tagged = RegionVolumeEvaluator.BuildTaggedWireframe(rr, deformed, edits.AddIndices);

        foreach (var (a, b, aAdded, bAdded) in tagged.Edges)
        {
            if (aAdded && bAdded) segs.Add((a, b, RegionEditGreen));
            else if (!aAdded && !bAdded) segs.Add((a, b, RegionWireCyan));
            else
            {
                var mid = (a + b) * 0.5f;
                if (aAdded) { segs.Add((a, mid, RegionEditGreen)); segs.Add((mid, b, RegionWireCyan)); }
                else { segs.Add((a, mid, RegionWireCyan)); segs.Add((mid, b, RegionEditGreen)); }
            }
        }

        // Node crosses: red for removed vertices (no edges to recolor); green for any added vertex that
        // didn't form a triangle (isolated — neighbors not all members yet), so it's still visible.
        float size = tagged.AverageEdgeLength > 1e-4f ? tagged.AverageEdgeLength * 0.6f : 0.5f;
        AppendNodeCrosses(segs, edits.RemoveIndices, deformed, RegionEditRed, size);
        foreach (var idx in edits.AddIndices)
            if (!tagged.PresentAddedIndices.Contains(idx))
                AppendCross(segs, idx, deformed, RegionEditGreen, size);
        return segs;
    }

    /// <summary>End-Cap-mode (or invalid-patch) edit decoration: just the node crosses — green for
    /// added vertices, red for removed — with no half-edge recolor (no patch wireframe is drawn).
    /// <paramref name="sizeHint"/> overrides the auto size when the patch has no edges to measure.</summary>
    private List<(OpenTK.Mathematics.Vector3 A, OpenTK.Mathematics.Vector3 B, OpenTK.Mathematics.Vector3 Color)> BuildEditNodeCrosses(
        RegionVolumeEvaluator.ResolvedRegion? rr, OpenTK.Mathematics.Vector3[] deformed, RegionVolumeEvaluator.MatchedEdits edits, float? sizeHint)
    {
        var segs = new List<(OpenTK.Mathematics.Vector3, OpenTK.Mathematics.Vector3, OpenTK.Mathematics.Vector3)>();
        float size = sizeHint
            ?? (rr != null ? RegionVolumeEvaluator.BuildTaggedWireframe(rr, deformed, edits.AddIndices).AverageEdgeLength * 0.6f : 0f);
        if (size <= 1e-4f) size = 0.5f;
        AppendNodeCrosses(segs, edits.AddIndices, deformed, RegionEditGreen, size);
        AppendNodeCrosses(segs, edits.RemoveIndices, deformed, RegionEditRed, size);
        return segs;
    }

    private static void AppendNodeCrosses(
        List<(OpenTK.Mathematics.Vector3 A, OpenTK.Mathematics.Vector3 B, OpenTK.Mathematics.Vector3 Color)> segs,
        IEnumerable<int> indices, OpenTK.Mathematics.Vector3[] deformed, OpenTK.Mathematics.Vector3 color, float size)
    {
        foreach (var idx in indices) AppendCross(segs, idx, deformed, color, size);
    }

    private static void AppendCross(
        List<(OpenTK.Mathematics.Vector3 A, OpenTK.Mathematics.Vector3 B, OpenTK.Mathematics.Vector3 Color)> segs,
        int idx, OpenTK.Mathematics.Vector3[] deformed, OpenTK.Mathematics.Vector3 color, float size)
    {
        if (idx < 0 || idx >= deformed.Length) return;
        var c = deformed[idx];
        segs.Add((c - new OpenTK.Mathematics.Vector3(size, 0, 0), c + new OpenTK.Mathematics.Vector3(size, 0, 0), color));
        segs.Add((c - new OpenTK.Mathematics.Vector3(0, size, 0), c + new OpenTK.Mathematics.Vector3(0, size, 0), color));
        segs.Add((c - new OpenTK.Mathematics.Vector3(0, 0, size), c + new OpenTK.Mathematics.Vector3(0, 0, size), color));
    }

    /// <summary>Matches the region's curated edits to current-mesh vertex indices for the overlay's
    /// add/remove coloring. Returns null when the region has no edits (so the overlay takes the plain
    /// cyan path). Matched against the sliders-0 mesh (the space edits are stored in).</summary>
    private RegionVolumeEvaluator.MatchedEdits? MatchRegionEditsForOverlay(VM_CharacterViewer viewer, NamedRegion model)
    {
        if (model?.VertexEdits == null || model.VertexEdits.Count == 0) return null;
        int weight = model.DefiningWeight >= 0 ? model.DefiningWeight : (_parent?.PreviewWeight ?? 0);
        var zeroed = viewer.BodyShape().GetZeroedShapePositions(model.ShapeName, weight);
        if (zeroed == null || zeroed.Length == 0) return null;
        var refs = new List<RegionVolumeEvaluator.VertexEditRef>(model.VertexEdits.Count);
        foreach (var e in model.VertexEdits)
            if (e != null)
                refs.Add(new RegionVolumeEvaluator.VertexEditRef(new OpenTK.Mathematics.Vector3(e.X, e.Y, e.Z), e.Additive, e.IndexHint));
        return RegionVolumeEvaluator.MatchVertexEdits(zeroed, refs, RegionVolumeEvaluator.DefaultVertexEditMatchEps);
    }

    /// <summary>How the selected region is visualized in the viewer. End-Cap (default) shows just the
    /// cyan cut contour; Solid draws the whole region as a magenta filled object (visible through the
    /// body) with cyan vertices + edges on top. Not persisted — a viewing preference, reset per session.</summary>
    public RegionViewModeKind RegionViewMode { get; set; } = RegionViewModeKind.EndCap;

    /// <summary>Combo options for the region view-mode toggle.</summary>
    public static System.Array RegionViewModeOptions { get; } = System.Enum.GetValues(typeof(RegionViewModeKind));

    private void OnRegionViewModeChanged() => RefreshRegionOverlay();

    private VM_NamedKeyVertex AddBoxRow(
        string shapeName,
        OpenTK.Mathematics.Vector3 boxMin,
        OpenTK.Mathematics.Vector3 boxMax,
        BoundingBoxCriterion criterion)
    {
        var model = new NamedKeyVertex
        {
            Name = NextDefaultName("KV", KeyVertices.Select(k => k.Name)),
            ShapeName = shapeName,
            Strategy = KeyVertexStrategy.BoundingBox,
            BoxMinX = boxMin.X, BoxMinY = boxMin.Y, BoxMinZ = boxMin.Z,
            BoxMaxX = boxMax.X, BoxMaxY = boxMax.Y, BoxMaxZ = boxMax.Z,
            Criterion = criterion,
        };
        var vm = new VM_NamedKeyVertex(model, this);
        KeyVertices.Add(vm);
        SelectedKeyVertex = vm;
        return vm;
    }

    /// <summary>
    /// Counts of <see cref="VM_NamedKeyVertex"/> rows whose <see cref="VM_NamedKeyVertex.ResolutionState"/>
    /// is not <see cref="KeyVertexResolutionState.Resolved"/>. Updated by
    /// <see cref="RecomputeKeyVertexResolutionStates"/>; drives the unresolved-KV banner above the grid.
    /// <see cref="HasUnresolvedKeyVertices"/> is the bool variant for binding to
    /// <c>BoolToVisibilityConverter</c> (the int variant misbehaves with WPF DataTrigger Value="0"
    /// — see <see cref="HasDuplicateKeyVertexNames"/> for the same reasoning).
    /// </summary>
    public int UnresolvedKeyVertexCount { get; set; }
    public bool HasUnresolvedKeyVertices { get; set; }

    /// <summary>Region analogs of <see cref="UnresolvedKeyVertexCount"/> /
    /// <see cref="HasUnresolvedKeyVertices"/>: count of <see cref="VM_NamedRegion"/> rows whose
    /// <see cref="VM_NamedRegion.ResolutionState"/> is not <see cref="RegionResolutionState.Resolved"/>,
    /// plus the bool variant for the unresolved-region banner. Updated by
    /// <see cref="RecomputeRegionResolutionStates"/>.</summary>
    public int UnresolvedRegionCount { get; set; }
    public bool HasUnresolvedRegions { get; set; }

    /// <summary>Called from <see cref="CaptureFingerprintFromActiveViewer"/> after the fingerprint
    /// is refreshed. Rewrites <see cref="VM_NamedKeyVertex.ShapeName"/> on any row whose shape no
    /// longer exists in the loaded mesh, using the largest-shape-by-vertex-count heuristic to pick
    /// the new target (the body torso reliably dominates over sub-shapes like
    /// <c>3BA_Vagina</c> / <c>3BA_Anus</c>). Explicit-strategy rows get their <see cref="VM_NamedKeyVertex.NeedsRepick"/>
    /// flag set because their stored index almost certainly points at unrelated anatomy on the
    /// new topology; BoundingBox-strategy rows self-heal on the next <see cref="RefreshBoundingBoxMarkers"/>
    /// pass via the box scanner. Ambiguous cases (two equally-large candidate shapes, or the row
    /// shape already matches another row that resolves correctly) are left alone with a single
    /// log line so the user sees what was skipped.</summary>
    private void AutoRemapKeyVertexShapeNames(IReadOnlyDictionary<string, int> currentShapes)
    {
        if (currentShapes == null || currentShapes.Count == 0) return;
        if (KeyVertices.Count == 0) return;

        var loadedShapeSet = new HashSet<string>(currentShapes.Keys, StringComparer.OrdinalIgnoreCase);

        // Build the set of profile shape names that DO currently resolve. We won't remap onto
        // a target that's already claimed by a resolving row, because that would silently merge
        // two distinct shape references onto one mesh and create cross-contamination.
        var claimedTargets = new HashSet<string>(
            KeyVertices
                .Select(k => k.ShapeName ?? "")
                .Where(s => !string.IsNullOrEmpty(s) && loadedShapeSet.Contains(s)),
            StringComparer.OrdinalIgnoreCase);

        // For each distinct unresolved shape name in the profile, pick at most one remap target.
        var unresolvedSources = KeyVertices
            .Select(k => k.ShapeName ?? "")
            .Where(s => !string.IsNullOrEmpty(s) && !loadedShapeSet.Contains(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (unresolvedSources.Count == 0) return;

        // Heuristic: the loaded shape with the largest vertex count is the main body. Reject if
        // two shapes tie for the maximum (ambiguous), or if it's already claimed.
        var ranked = currentShapes
            .OrderByDescending(kvp => kvp.Value)
            .ToList();
        string? primaryTarget = null;
        if (ranked.Count > 0)
        {
            int top = ranked[0].Value;
            int tieCount = ranked.Count(kvp => kvp.Value == top);
            if (tieCount == 1) primaryTarget = ranked[0].Key;
        }

        var remaps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var skipped = new List<string>();
        foreach (var src in unresolvedSources)
        {
            // If we can't pick a single primary, or it's already in use by another resolving
            // row, we can't safely remap without prompting — leave it for the user.
            if (primaryTarget == null || claimedTargets.Contains(primaryTarget))
            {
                skipped.Add(src);
                continue;
            }
            remaps[src] = primaryTarget;
            // Claim the target so a second unresolved source can't also collapse onto it.
            claimedTargets.Add(primaryTarget);
            primaryTarget = null;
        }

        if (remaps.Count == 0 && skipped.Count == 0) return;

        int remapped = 0, flaggedForRepick = 0;
        if (remaps.Count > 0)
        {
            foreach (var kv in KeyVertices)
            {
                var src = kv.ShapeName ?? "";
                if (!remaps.TryGetValue(src, out var dst)) continue;
                kv.ShapeName = dst;
                remapped++;
                if (kv.Strategy == KeyVertexStrategy.Explicit)
                {
                    kv.NeedsRepick = true;
                    flaggedForRepick++;
                }
            }
        }

        var logger = _parent?.Logger;
        if (logger != null)
        {
            if (remaps.Count > 0)
            {
                var pairs = string.Join(", ", remaps.Select(kvp => $"'{kvp.Key}' -> '{kvp.Value}'"));
                logger.LogMessage($"BodyTypeProfile: Capture remapped {remapped} key vertex shape name(s): {pairs}. {flaggedForRepick} Explicit row(s) flagged for re-pick.");
            }
            if (skipped.Count > 0)
            {
                logger.LogMessage($"BodyTypeProfile: Capture left {skipped.Count} unresolved shape name(s) alone (ambiguous target on loaded mesh): {string.Join(", ", skipped.Select(s => "'" + s + "'"))}");
            }
        }
    }

    /// <summary>Recomputes <see cref="VM_NamedKeyVertex.ResolutionState"/> for every row in
    /// <see cref="KeyVertices"/> against the active viewer, plus the aggregate
    /// <see cref="UnresolvedKeyVertexCount"/> / <see cref="HasUnresolvedKeyVertices"/> that drive
    /// the editor's banner. Called at the tail of <see cref="RefreshMeasurementValues"/> so the
    /// state tracks every preset/weight/mesh change. O(n) in KV count — negligible at typical
    /// profile sizes (the live shape lookup per row is a single dictionary probe).</summary>
    private void RecomputeKeyVertexResolutionStates()
    {
        using var perf = UiPerfTrace.Measure("RecomputeKeyVertexResolutionStates");
        var viewer = ActiveViewer;
        if (viewer == null)
        {
            foreach (var kv in KeyVertices)
            {
                kv.ResolutionState = KeyVertexResolutionState.Unknown;
            }
            UnresolvedKeyVertexCount = 0;
            HasUnresolvedKeyVertices = false;
            return;
        }

        var counts = viewer.GetCurrentShapeVertexCounts();
        int unresolved = 0;
        foreach (var kv in KeyVertices)
        {
            // Region rows resolve against the referenced region's shape (the row's own ShapeName is
            // not used for picking); an empty/missing region reads as ShapeNotLoaded.
            string effectiveShape = kv.ShapeName;
            if (kv.Strategy == KeyVertexStrategy.Region)
            {
                var regionVm = string.IsNullOrEmpty(kv.RegionRefName)
                    ? null
                    : Regions.FirstOrDefault(r => string.Equals(r.Name, kv.RegionRefName, StringComparison.Ordinal));
                effectiveShape = regionVm?.ShapeName ?? "";
            }

            KeyVertexResolutionState state;
            if (kv.NeedsRepick && kv.Strategy == KeyVertexStrategy.Explicit)
            {
                state = KeyVertexResolutionState.NeedsRepick;
            }
            else if (string.IsNullOrEmpty(effectiveShape))
            {
                state = KeyVertexResolutionState.ShapeNotLoaded;
            }
            else if (!counts.TryGetValue(effectiveShape, out int n))
            {
                state = KeyVertexResolutionState.ShapeNotLoaded;
            }
            else if (kv.VertexIndex < 0 || kv.VertexIndex >= n)
            {
                state = KeyVertexResolutionState.IndexOutOfRange;
            }
            else
            {
                state = KeyVertexResolutionState.Resolved;
            }

            kv.ResolutionState = state;
            if (state != KeyVertexResolutionState.Resolved) unresolved++;
        }

        UnresolvedKeyVertexCount = unresolved;
        HasUnresolvedKeyVertices = unresolved > 0;
    }

    /// <summary>Flags every <see cref="VM_NamedRegion"/> whose trimmed Name collides with another
    /// row's. Region analog of <see cref="RecomputeDuplicateKeyVertexNames"/>.</summary>
    private void RecomputeDuplicateRegionNames()
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var r in Regions)
        {
            var name = (r.Name ?? "").Trim();
            if (name.Length == 0) continue;
            counts[name] = counts.TryGetValue(name, out var c) ? c + 1 : 1;
        }
        int dupNames = 0;
        foreach (var r in Regions)
        {
            var name = (r.Name ?? "").Trim();
            r.HasDuplicateName = name.Length > 0 && counts.TryGetValue(name, out var c) && c > 1;
        }
        foreach (var kvp in counts) if (kvp.Value > 1) dupNames++;
        DuplicateRegionCount = dupNames;
        HasDuplicateRegionNames = dupNames > 0;
    }

    /// <summary>Region analogs of <see cref="DuplicateKeyVertexCount"/> /
    /// <see cref="HasDuplicateKeyVertexNames"/>: count of distinct duplicate region names (each
    /// shared name counted once) plus the bool variant for the duplicate-region banner.</summary>
    public int DuplicateRegionCount { get; set; }
    public bool HasDuplicateRegionNames { get; set; }

    /// <summary>Region analog of <see cref="RecomputeKeyVertexResolutionStates"/>: resolves every
    /// <see cref="VM_NamedRegion"/>'s box against the active mesh and records the per-row
    /// <see cref="VM_NamedRegion.ResolutionState"/> + <see cref="VM_NamedRegion.ResolveDiagnostic"/>,
    /// plus the aggregate <see cref="UnresolvedRegionCount"/> / <see cref="HasUnresolvedRegions"/> that
    /// drive the editor's banner. Resolves against whatever mesh is currently loaded — the live-readout
    /// analog; the loop-count / watertightness verdict is stable enough across presets for authoring
    /// feedback, while the scan path re-resolves per weight against the sliders-0 mesh for the actual
    /// values. Empty-name rows stay <see cref="RegionResolutionState.Unknown"/> and are not counted
    /// (an unnamed region can't be referenced by a measurement; the name is the user's to fill in).</summary>
    private void RecomputeRegionResolutionStates()
    {
        using var perf = UiPerfTrace.Measure("RecomputeRegionResolutionStates");
        var viewer = ActiveViewer;
        if (viewer == null)
        {
            foreach (var r in Regions)
            {
                r.ResolutionState = RegionResolutionState.Unknown;
                r.ResolveDiagnostic = "";
            }
            UnresolvedRegionCount = 0;
            HasUnresolvedRegions = false;
            return;
        }

        int unresolved = 0;
        foreach (var r in Regions)
        {
            var model = r.DumpToModel();
            if (string.IsNullOrEmpty(model.Name))
            {
                r.ResolutionState = RegionResolutionState.Unknown;
                r.ResolveDiagnostic = "Region has no name.";
                continue;
            }

            // Resolve once against the sliders-0 mesh (cached). The verdict (loop count /
            // watertightness) is a property of the box vs the topology-stable zeroed mesh, so it's
            // stable across presets — the old per-preset re-clip is exactly what caused "Bad box"
            // when switching presets.
            var rr = GetOrResolveRegion(viewer, model);
            if (rr == null)
            {
                r.ResolutionState = RegionResolutionState.ShapeNotLoaded;
                r.ResolveDiagnostic = "No sliders-0 geometry for this shape on the active mesh.";
                unresolved++;
                continue;
            }

            if (rr.IsValid)
            {
                r.ResolutionState = RegionResolutionState.Resolved;
                // Report the LIVE volume (baked set evaluated against the current deformed mesh), so
                // the tooltip tracks the previewed preset — matching the Measurements Live column.
                // Falls back to the zeroed reference volume when no deformed geometry is loaded.
                var deformed = viewer.GetShapePositions(model.ShapeName);
                double vol = (deformed != null && deformed.Length > 0)
                    ? RegionVolumeEvaluator.ComputeVolume(rr, deformed, rr.CapMode)
                    : rr.ZeroedVolume;
                r.ResolveDiagnostic = $"{rr.LoopCount} cap loop(s), volume {vol:F1}";
            }
            else
            {
                // Separate "shape not loaded" (amber/transient — load a preview NPC) from a genuine
                // box-geometry rejection (red — the box needs re-authoring) for the badge color.
                r.ResolutionState = rr.Diagnostic.Contains("no loaded geometry", StringComparison.OrdinalIgnoreCase)
                    ? RegionResolutionState.ShapeNotLoaded
                    : RegionResolutionState.Invalid;
                r.ResolveDiagnostic = rr.Diagnostic;
                unresolved++;
            }
        }

        UnresolvedRegionCount = unresolved;
        HasUnresolvedRegions = unresolved > 0;
    }

    /// <summary>Everything the image windows need to draw measurement overlays, snapshotted on the UI
    /// thread so the render thread only reads immutable copies: the key vertices by name, a resolver
    /// over the region definitions (first row wins on a duplicate name), and each measurement's line
    /// spec by name (first row wins, matching the evaluator). Regions are not resolved here: the
    /// editor's viewer may have no body loaded yet when a window opens, so each one is resolved
    /// against the scene it is drawn on (<see cref="OverlayRegionResolver"/>).</summary>
    internal (IReadOnlyDictionary<string, NamedKeyVertex> KeyVertsByName,
              OverlayRegionResolver Regions,
              IReadOnlyDictionary<string, VM_BodyTypeProfile.MeasurementLineSpec> SpecsByName)
        SnapshotMeasurementOverlayInputs()
    {
        var keyVertsByName = KeyVertices
            .Where(k => !string.IsNullOrEmpty(k.Name))
            .GroupBy(k => k.Name)
            .ToDictionary(g => g.Key, g => g.First().DumpToModel(), StringComparer.Ordinal);

        var regions = new OverlayRegionResolver(Regions.Select(r => r.DumpToModel()), _parent?.PreviewWeight ?? 0);

        var specs = new Dictionary<string, VM_BodyTypeProfile.MeasurementLineSpec>(StringComparer.Ordinal);
        foreach (var m in Measurements)
        {
            if (m == null || string.IsNullOrEmpty(m.Name) || specs.ContainsKey(m.Name)) continue;
            specs[m.Name] = LineSpecOf(m);
        }
        return (keyVertsByName, regions, specs);
    }

    /// <summary>
    /// Re-evaluates every measurement against <see cref="ActiveViewer"/> and writes the
    /// result back into each <see cref="VM_MeasurementDefinition.LiveValue"/>. Called after
    /// any structural change (vertex add, measurement edit) and externally when the viewer's
    /// preset/weight changes.
    /// </summary>
    public void RefreshMeasurementValues()
    {
        // Inside a batch (undo restore, bulk load) run once when the batch closes.
        if (DeferRefreshIfBatching()) return;
        using var perf = UiPerfTrace.Measure("RefreshMeasurementValues");
        var viewer = ActiveViewer;

        RefreshBoundingBoxMarkers(viewer);
        // Re-push the preview marker for whatever row is currently selected so it tracks
        // mesh deformation (preset/weight changes) and BB re-resolution. RefreshBoundingBoxMarkers
        // has just updated kv.VertexIndex for BB rows, so this picks up the new resolved vertex.
        // No-op for Explicit rows where the index doesn't change, but TryGetCurrentVertex still
        // pulls a fresh CpuPositions slot in case the underlying mesh deformed.
        var selKv = SelectedKeyVertex;
        if (viewer != null && selKv != null
            && !string.IsNullOrEmpty(selKv.ShapeName)
            && selKv.VertexIndex >= 0)
        {
            viewer.BodyShape().SetPreviewKeyVertex(selKv.ShapeName, selKv.VertexIndex);
        }

        if (Measurements.Count == 0)
        {
            RefreshMeasurementHighlight();
            RecomputeKeyVertexResolutionStates();
            RecomputeRegionResolutionStates();
            // Repaint the selected region's cap-loop overlay against the now-current deformed mesh.
            // RefreshMeasurementValues fires on every BodySlideApplied (preset/weight change), so
            // this is what makes the overlay follow the body across presets.
            RefreshRegionOverlay();
            return;
        }

        var keyVertsByName = KeyVertices
            .Where(k => !string.IsNullOrEmpty(k.Name))
            .GroupBy(k => k.Name)
            .ToDictionary(g => g.Key, g => g.First().DumpToModel(), StringComparer.Ordinal);

        // Live readout for RegionVolume measurements: each region is resolved ONCE against the
        // sliders-0 mesh (cached via GetOrResolveRegion) so the baked vertex set is preset-stable;
        // TryEvaluateRegionVolume then evaluates that set against the live deformed positions, so the
        // Live column tracks the previewed preset/weight. Built only when the profile actually has
        // region-volume measurements, so distance-only profiles pay nothing. Resolving against the
        // zeroed mesh (not the deformed one) is the fix for the region going "Bad box" / blank after
        // a preset switch.
        Dictionary<string, RegionVolumeEvaluator.ResolvedRegion>? resolvedRegions = null;
        if (viewer != null
            && Regions.Count > 0
            && (Measurements.Any(m => m != null && MeasurementMath.ReadsRegion(m.Kind))
                || KeyVertices.Any(k => k != null && k.Strategy == KeyVertexStrategy.Region)))
        {
            resolvedRegions = new Dictionary<string, RegionVolumeEvaluator.ResolvedRegion>(StringComparer.Ordinal);
            foreach (var r in Regions)
            {
                var rm = r.DumpToModel();
                if (string.IsNullOrEmpty(rm.Name) || resolvedRegions.ContainsKey(rm.Name)) continue;
                var rr = GetOrResolveRegion(viewer, rm);
                if (rr != null) resolvedRegions[rm.Name] = rr;
            }
        }

        var liveTraceCache = new Dictionary<string, TorsoTraceEvaluator.Trace?>(StringComparer.Ordinal);
        foreach (var m in Measurements)
        {
            if (viewer == null)
            {
                m.LiveValue = null;
                continue;
            }
            if (m.Kind == MeasurementKind.TorsoTrace)
            {
                // Cuts the shape's triangles once per refresh (shared by the TorsoTrace rows), like Evaluate.
                m.LiveValue = BodySlideMeasurementEvaluator.TryEvaluateTorsoTrace(
                    m.DumpToModel(), keyVertsByName,
                    (shape, idx) => viewer.TryGetCurrentVertex(shape, idx, out var p) ? (OpenTK.Mathematics.Vector3?)p : null,
                    shape => viewer.GetShapePositions(shape),
                    shape => viewer.GetShapeBoneInfo(shape),
                    resolvedRegions,
                    shape => viewer.BodyShape().GetZeroedShapePositions(shape, 0),
                    shape => viewer.GetShapeIndices(shape),
                    liveTraceCache,
                    out float tv, out _)
                    ? tv
                    : (float?)null;
                continue;
            }
            if (m.Kind == MeasurementKind.MidlineProfile)
            {
                m.LiveValue = BodySlideMeasurementEvaluator.TryEvaluateMidlineProfile(
                    m.DumpToModel(), keyVertsByName,
                    (shape, idx) => viewer.TryGetCurrentVertex(shape, idx, out var p) ? (OpenTK.Mathematics.Vector3?)p : null,
                    shape => viewer.GetShapePositions(shape),
                    shape => viewer.GetShapeBoneInfo(shape),
                    resolvedRegions,
                    shape => viewer.BodyShape().GetZeroedShapePositions(shape, 0),
                    shape => viewer.GetShapeIndices(shape),
                    out float mv, out _)
                    ? mv
                    : (float?)null;
                continue;
            }
            if (MeasurementMath.ReadsRegion(m.Kind))
            {
                // RegionVolume / Girth read a baked region + the shape's deformed positions, not key
                // vertices, so they take the dedicated evaluator path (same as Evaluate's branch).
                m.LiveValue = BodySlideMeasurementEvaluator.TryEvaluateRegionMeasurement(
                    m.DumpToModel(), resolvedRegions,
                    shape => viewer.GetShapePositions(shape),
                    out float rv, out _)
                    ? rv
                    : (float?)null;
                continue;
            }
            // Ratios are filled by the post-pass below, from the other rows' live values.
            if (m.Kind == MeasurementKind.MeasurementRatio) continue;
            if (MeasurementMath.TryEvaluate(m.DumpToModel(), keyVertsByName,
                (shape, idx) => viewer.TryGetCurrentVertex(shape, idx, out var p) ? (OpenTK.Mathematics.Vector3?)p : null,
                shape => viewer.GetShapePositions(shape),
                shape => viewer.GetShapeBoneInfo(shape),
                resolvedRegions,
                shape => viewer.BodyShape().GetZeroedShapePositions(shape, 0),
                shape => viewer.GetShapeIndices(shape),
                out float v))
            {
                m.LiveValue = v;
            }
            else
            {
                m.LiveValue = null;
            }
        }

        // MeasurementRatio rows read the other rows' live values by name (first row wins), so they
        // run after everything else — the same post-pass as BodySlideMeasurementEvaluator.Evaluate.
        if (viewer != null && Measurements.Any(m => m.Kind == MeasurementKind.MeasurementRatio))
        {
            var live = new Dictionary<string, float>(StringComparer.Ordinal);
            var defs = new List<MeasurementDefinition>(Measurements.Count);
            foreach (var m in Measurements)
            {
                var def = m.DumpToModel();
                defs.Add(def);
                if (m.Kind != MeasurementKind.MeasurementRatio && m.LiveValue.HasValue
                    && !string.IsNullOrEmpty(def.Name) && !live.ContainsKey(def.Name))
                    live[def.Name] = m.LiveValue.Value;
            }
            MeasurementMath.EvaluateMeasurementRatios(defs, live);
            foreach (var m in Measurements)
                if (m.Kind == MeasurementKind.MeasurementRatio)
                    m.LiveValue = live.TryGetValue(m.Name?.Trim() ?? "", out var rv) ? rv : null;
        }

        RefreshMeasurementHighlight();
        RefreshPreviewDescriptors();
        RecomputeKeyVertexResolutionStates();
        RecomputeRegionResolutionStates();
        // Repaint the selected region's cap-loop overlay against the now-current deformed mesh so it
        // follows the body across preset/weight changes (this method runs on every BodySlideApplied).
        RefreshRegionOverlay();
    }

    /// <summary>Rebuilds <see cref="PreviewMatches"/> from the current <see cref="VM_MeasurementDefinition.LiveValue"/>s
    /// on every <see cref="Rules"/> row. Unlike <c>BodySlideMeasurementEvaluator.Evaluate</c> this
    /// ignores the <see cref="VM_MeasurementRule.IsDraft"/> flag so the user can see what draft
    /// rules would produce without flipping the flag (which would leak descriptors into the real
    /// patcher pipeline). The pass reads the previewed preset's slider values (the Sliders tab's
    /// unsaved edits included) and is seeded with its stored Manual annotations, so Slider and
    /// DescriptorRef conditions behave as in the production evaluator. Each match row carries a trace of the specific conditions that
    /// fired, so calibration is a glance, not a hunt.</summary>
    public void RefreshPreviewDescriptors()
    {
        using var perf = UiPerfTrace.Measure("RefreshPreviewDescriptors");
        var meas = new Dictionary<string, float>(StringComparer.Ordinal);
        foreach (var m in Measurements)
        {
            if (m.LiveValue.HasValue) meas[m.Name] = m.LiveValue.Value;
        }

        PreviewMatches.Clear();
        int drafts = 0, promoted = 0;

        // Same dependency-ordered pass + per-Category default materialization the production
        // evaluator uses (BodySlideMeasurementEvaluator.RunClassifierRules), so DescriptorRef-kind
        // conditions see the upstream matches — including a Category's materialized default value —
        // by the time their parent rule's predicate runs. The preview pane is intentionally not
        // gated on IsDraft (the user wants to see what draft rules would emit), so aggregators
        // referencing draft descriptors light up here. Materialized Category defaults are not shown
        // as their own rows; only their visibility to aggregators matters for the preview.
        var eligibleModels = new List<MeasurementRule>();
        var ruleVMByModel = new Dictionary<MeasurementRule, VM_MeasurementRule>(ReferenceEqualityComparer.Instance);
        foreach (var r in Rules)
        {
            if (r == null) continue;
            if (string.IsNullOrEmpty(r.DescriptorCategory)) continue;
            if (string.IsNullOrEmpty(r.DescriptorValue)) continue;
            var m = r.DumpToModel();
            // Gender gate as in FilterEligibleRules: a rule for the other gender must not fire on
            // the previewed preset (a Male-only Build:Powerful has none of the Female rule's guards).
            if (!BodySlideMeasurementEvaluator.RuleGenderMatches(m.Gender, _parent?.PreviewGender)) continue;
            eligibleModels.Add(m);
            ruleVMByModel[m] = r;
        }

        // External seed, mirroring the production evaluator: the previewed preset's stored Manual
        // annotations, so DescriptorRef conditions gate here exactly like at scan time. Empty when
        // no preset is loaded (bare-NPC preview).
        var previewPresetModel = _parent?.PreviewPresetModel;
        HashSet<(string Category, string Value)> externals;
        if (previewPresetModel != null)
        {
            externals = BodySlideMeasurementEvaluator.CollectExternalDescriptors(previewPresetModel, _parent!.PreviewWeight);
        }
        else
        {
            externals = new HashSet<(string Category, string Value)>();
        }

        var previewSliders = previewPresetModel != null && _parent != null
            ? SliderSample.For(previewPresetModel, _parent.PreviewWeight)
            : null;
        var previewDefaults = BodySlideMeasurementEvaluator.RunClassifierRules(
            eligibleModels, meas, _defaultValueByCategory,
            (model, matched) =>
            {
                var sourceVm = ruleVMByModel[model];
                PreviewMatches.Add(new VM_PreviewMatch
                {
                    Category = sourceVm.DescriptorCategory,
                    Value = sourceVm.DescriptorValue,
                    IsDraft = sourceVm.IsDraft,
                    ConditionTrace = BuildMatchTrace(model, meas, matched, previewSliders),
                });
                if (sourceVm.IsDraft) drafts++; else promoted++;
            },
            externals,
            previewSliders);

        if (meas.Count == 0)
        {
            PreviewStatus = "No live measurements (load a preset in the viewer).";
        }
        else if (PreviewMatches.Count == 0)
        {
            PreviewStatus = $"0 matches out of {eligibleModels.Count} rule{(eligibleModels.Count == 1 ? "" : "s")}.";
        }
        else
        {
            string summary = promoted > 0 && drafts > 0
                ? $"{promoted} promoted + {drafts} draft"
                : promoted > 0
                    ? $"{promoted} promoted"
                    : $"{drafts} draft";
            PreviewStatus = $"{PreviewMatches.Count} match{(PreviewMatches.Count == 1 ? "" : "es")} ({summary}) of {eligibleModels.Count} rule{(eligibleModels.Count == 1 ? "" : "s")}.";
        }

        // Publish the firing-descriptor set + live state for the per-condition readouts, then
        // refresh them so each condition's green/red badge reflects this preset. The set mirrors
        // the evaluator's matched set: rule matches PLUS the Category defaults that materialized
        // PLUS the external seeds, so a DescriptorRef condition pointing at a default value — or
        // at a slider-assigned/manual label — reads as satisfied here too.
        var matched = new HashSet<(string Category, string Value)>();
        foreach (var pm in PreviewMatches) matched.Add((pm.Category, pm.Value));
        foreach (var d in previewDefaults) matched.Add((d.Category, d.Value));
        foreach (var e in externals) matched.Add(e);
        PreviewMatchedDescriptors = matched;
        HasLivePreview = meas.Count > 0;
        RefreshAllConditionReadouts();
    }

    private static string BuildMatchTrace(
        MeasurementRule rule,
        IReadOnlyDictionary<string, float> meas,
        IReadOnlySet<(string Category, string Value)>? matched = null,
        SliderSample? sliders = null)
    {
        if (rule.GroupsORlogic == null) return "";
        foreach (var g in rule.GroupsORlogic)
        {
            if (g?.ConditionsANDlogic == null || g.ConditionsANDlogic.Count == 0) continue;
            bool allMatch = true;
            var parts = new List<string>(g.ConditionsANDlogic.Count);
            foreach (var c in g.ConditionsANDlogic)
            {
                if (c == null) { allMatch = false; break; }
                if (c.Kind == MeasurementConditionKind.DescriptorRef)
                {
                    if (string.IsNullOrEmpty(c.RefCategory) || string.IsNullOrEmpty(c.RefValue))
                    {
                        allMatch = false;
                        break;
                    }
                    bool present = matched != null && matched.Contains((c.RefCategory, c.RefValue));
                    bool fires = c.Negate ? !present : present;
                    if (!fires) { allMatch = false; break; }
                    string negPrefix = c.Negate ? "NOT " : "";
                    parts.Add($"{negPrefix}{c.RefCategory}:{c.RefValue}");
                }
                else if (c.Kind == MeasurementConditionKind.Slider)
                {
                    if (!MeasurementMath.SliderConditionMatches(c, sliders)) { allMatch = false; break; }
                    var sv = MeasurementMath.ReadSliderValue(c, sliders);
                    parts.Add($"{c.SliderName} ({c.SliderType})={sv:F1} {ComparatorSymbol(c.Comparator)} {c.Value:0.###}");
                }
                else
                {
                    if (string.IsNullOrEmpty(c.MeasurementName)) { allMatch = false; break; }
                    if (!meas.TryGetValue(c.MeasurementName, out var v)) { allMatch = false; break; }
                    if (!MeasurementMath.Compare(v, c.Comparator, c.Value)) { allMatch = false; break; }
                    parts.Add($"{c.MeasurementName}={v:F3} {ComparatorSymbol(c.Comparator)} {c.Value:F3}");
                }
            }
            if (allMatch) return string.Join("  AND  ", parts);
        }
        return "";
    }

    private static string ComparatorSymbol(MeasurementComparator c) => c switch
    {
        MeasurementComparator.LessThan => "<",
        MeasurementComparator.LessThanOrEqual => "<=",
        MeasurementComparator.GreaterThan => ">",
        MeasurementComparator.GreaterThanOrEqual => ">=",
        MeasurementComparator.EqualTo => "==",
        MeasurementComparator.NotEqualTo => "!=",
        _ => "?",
    };

    /// <summary>
    /// Re-resolves every <see cref="KeyVertexStrategy.BoundingBox"/> row against the current
    /// mesh state and caches the resolved index onto the row VM (so the DataGrid reflects it,
    /// and <see cref="MeasurementMath"/> evaluators can read the cached index). When the index
    /// changes, also updates any corresponding orange pick in the viewer's Picks list via
    /// <see cref="BodyShapeViewerExtension.MigrateKeyVertexPick"/> — so entries the user has already
    /// sent to the viewer (via box-confirm or "Show Picks in Viewer") keep tracking live.
    /// <para>
    /// Does NOT push resolved positions to any renderer marker list by itself. Markers are
    /// added only when the user explicitly sends a KeyVertex to the viewer (box confirm →
    /// auto-add in <see cref="OnBoxPickedFromViewer"/>, or "Show Picks in Viewer" button),
    /// so merely defining a BB row in the profile doesn't cause a marker to appear.
    /// </para>
    /// </summary>
    private void RefreshBoundingBoxMarkers(VM_CharacterViewer viewer)
    {
        using var perf = UiPerfTrace.Measure("RefreshBoundingBoxMarkers");
        if (viewer == null) return;

        // Pre-snapshot every BB and Region row as a plain model so pair-sibling lookup can see the
        // peers without each FindBestInBox call rebuilding the snapshot. Keyed by VM identity so we
        // can pull the snapshot back out for the current row without a second DumpToModel.
        var bbSnapshots = new Dictionary<VM_NamedKeyVertex, NamedKeyVertex>(ReferenceEqualityComparer.Instance);
        foreach (var vm in KeyVertices)
        {
            if (vm.Strategy != KeyVertexStrategy.BoundingBox && vm.Strategy != KeyVertexStrategy.Region) continue;
            bbSnapshots[vm] = vm.DumpToModel();
        }

        Func<NamedKeyVertex, NamedKeyVertex?> findSibling = self =>
            MeasurementMath.FindPairSibling(self, bbSnapshots.Values);

        // Per-shape bone-info cache so a profile with many BoneTransition rows on the same
        // shape pays the lookup once. Most marker refreshes use Pinch/Bulge/AxisExtremum and
        // never trigger the fetch at all.
        var boneCache = new Dictionary<string, (int[]? Indices, float[]? Weights)>(StringComparer.OrdinalIgnoreCase);

        // Region member sets (resolved once against the zeroed mesh via GetOrResolveRegion), keyed by
        // region name. A null entry means the region is missing/unresolvable — its rows are skipped.
        var regionCache = new Dictionary<string, (HashSet<int>? Members, string ShapeName)>(StringComparer.Ordinal);

        foreach (var kv in KeyVertices)
        {
            if (kv.Strategy != KeyVertexStrategy.BoundingBox && kv.Strategy != KeyVertexStrategy.Region) continue;

            // Candidate shape + (for Region rows) member set.
            HashSet<int>? regionMembers = null;
            string shapeName = kv.ShapeName;
            if (kv.Strategy == KeyVertexStrategy.Region)
            {
                if (string.IsNullOrEmpty(kv.RegionRefName)) continue;
                if (!regionCache.TryGetValue(kv.RegionRefName, out var cachedRegion))
                {
                    cachedRegion = (null, "");
                    var regionVm = Regions.FirstOrDefault(r => string.Equals(r.Name, kv.RegionRefName, StringComparison.Ordinal));
                    if (regionVm != null)
                    {
                        var rr = GetOrResolveRegion(viewer, regionVm.DumpToModel());
                        if (rr != null && rr.MemberVertexIndices.Length > 0)
                        {
                            cachedRegion = (new HashSet<int>(rr.MemberVertexIndices), rr.ShapeName);
                        }
                    }
                    regionCache[kv.RegionRefName] = cachedRegion;
                }
                if (cachedRegion.Members == null) continue;
                regionMembers = cachedRegion.Members;
                shapeName = cachedRegion.ShapeName;
            }
            if (string.IsNullOrEmpty(shapeName)) continue;

            var positions = viewer.GetShapePositions(shapeName);
            if (positions == null || positions.Length == 0) continue;

            int[]? rowBoneIndices = null;
            float[]? rowBoneWeights = null;
            if (MeasurementMath.IsBoneTransitionCriterion(kv.Criterion))
            {
                if (!boneCache.TryGetValue(shapeName, out var cached))
                {
                    cached = viewer.GetShapeBoneInfo(shapeName);
                    boneCache[shapeName] = cached;
                }
                rowBoneIndices = cached.Indices;
                rowBoneWeights = cached.Weights;
            }

            var model = bbSnapshots[kv];
            int? idx = MeasurementMath.FindBestInBox(positions, model, kv.Criterion, findSibling, rowBoneIndices, rowBoneWeights, regionMembers);
            if (idx == null) continue;

            int oldIdx = kv.VertexIndex;
            kv.VertexIndex = idx.Value;

            // Keep any orange pick previously shown (via "Show Picks in Viewer" or on box
            // confirm) in sync with the newly-resolved index so selecting this KeyVertex
            // in the editor continues to green-highlight the right marker across preset/weight
            // switches. No-op when the pick isn't in the viewer's list yet.
            if (oldIdx >= 0 && oldIdx != idx.Value)
            {
                viewer.BodyShape().MigrateKeyVertexPick(shapeName, oldIdx, idx.Value);
            }
        }

        // Coordinate rows resolve differently from BoundingBox/Region: the stored zeroed-space anchor is
        // matched to the nearest vertex on the CURRENT zeroed (sliders-0, weight-0) mesh — renumber-/
        // variant-stable — and the resolved index is cached so the preview marker lands on the right vertex.
        // Per-shape zeroed arrays are fetched once.
        var zeroedCache = new Dictionary<string, OpenTK.Mathematics.Vector3[]?>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in KeyVertices)
        {
            if (kv.Strategy != KeyVertexStrategy.Coordinate) continue;
            if (string.IsNullOrEmpty(kv.ShapeName)) continue;
            if (!zeroedCache.TryGetValue(kv.ShapeName, out var zeroed))
            {
                zeroed = viewer.BodyShape().GetZeroedShapePositions(kv.ShapeName, 0);
                zeroedCache[kv.ShapeName] = zeroed;
            }
            if (zeroed == null || zeroed.Length == 0) continue;

            // Late capture: a row promoted to Coordinate while no viewer was attached has an unset
            // (all-zero) anchor but a valid hint index — fill the anchor from that index now.
            if (kv.CoordX == 0f && kv.CoordY == 0f && kv.CoordZ == 0f
                && kv.VertexIndex >= 0 && kv.VertexIndex < zeroed.Length)
            {
                var c = zeroed[kv.VertexIndex];
                kv.CoordX = c.X; kv.CoordY = c.Y; kv.CoordZ = c.Z;
            }

            int matched = RegionVolumeEvaluator.MatchNearestVertex(
                zeroed, new OpenTK.Mathematics.Vector3(kv.CoordX, kv.CoordY, kv.CoordZ), kv.VertexIndex);
            if (matched < 0) continue;
            int oldCoordIdx = kv.VertexIndex;
            kv.VertexIndex = matched;
            if (oldCoordIdx >= 0 && oldCoordIdx != matched)
            {
                viewer.BodyShape().MigrateKeyVertexPick(kv.ShapeName, oldCoordIdx, matched);
            }
        }
    }

    /// <summary>
    /// Pushes line segments for <see cref="SelectedMeasurement"/> into the active viewer's
    /// measurement-line overlay. PointDistance renders one A-B segment in the primary color;
    /// AxisDistance renders a four-segment decomposition (three axis-aligned legs A→P1→P2→B
    /// — one yellow for the measurement axis, two white for the secondary axes — plus a grey
    /// hypotenuse A-B) so the user can see how the A-B offset splits across axes, not just
    /// the slant; RatioDistance renders two segments (A-B primary, C-D secondary color).
    /// Clears the overlay when there is no selection, no viewer, or when the referenced
    /// vertices cannot be resolved.
    /// </summary>
    /// <summary>Builds the per-Y-bin paired-X debug overlay for the currently-edited box
    /// and pushes it through the viewer's measurement-line channel. Targets the pending
    /// box if one is open (so the overlay tracks live coord edits); otherwise targets the
    /// SelectedKeyVertex's stored box. Each occupied bin produces a single horizontal
    /// segment from its min-X vertex to its max-X vertex; the winner (largest Bulge width,
    /// smallest Pinch width) is drawn in cyan, the rest in white. Clears the line channel
    /// when there's no valid target or the criterion isn't a pair criterion. The internal
    /// <see cref="ShowBulgeOverlay"/> guard is intentional: callers from property-change
    /// subscriptions don't have to re-check the toggle.</summary>
    private void RefreshBulgeOverlay()
    {
        var viewer = ActiveViewer;
        if (viewer == null) return;
        if (!ShowBulgeOverlay) return;
        // The bulge debug overlay owns the measurement overlay while on: no region tint under it.
        viewer.BodyShape().SetMeasurementRegionTint(null);

        string? shapeName;
        float minX, minY, minZ, maxX, maxY, maxZ;
        BoundingBoxCriterion criterion;

        if (viewer.BodyShape().HasPendingBox && !string.IsNullOrEmpty(viewer.BodyShape().PendingBoxShapeName))
        {
            // Pending box wins because the user is actively editing — the overlay should
            // reflect the in-flight coords, not whatever was last confirmed.
            shapeName = viewer.BodyShape().PendingBoxShapeName;
            minX = viewer.BodyShape().PendingBoxMinX; maxX = viewer.BodyShape().PendingBoxMaxX;
            minY = viewer.BodyShape().PendingBoxMinY; maxY = viewer.BodyShape().PendingBoxMaxY;
            minZ = viewer.BodyShape().PendingBoxMinZ; maxZ = viewer.BodyShape().PendingBoxMaxZ;
            var expanded = ExpandSelectionToPersistedCriteria(viewer.BodyShape().PendingBoxFinalCriterion);
            criterion = expanded.Count > 0 ? expanded[0] : BoundingBoxCriterion.MaxX;
        }
        else
        {
            // Fall back to the selected row's committed box; nothing to draw if no row is
            // selected or it's an Explicit-strategy row.
            var sel = SelectedKeyVertex;
            if (sel == null || sel.Strategy != KeyVertexStrategy.BoundingBox)
            {
                viewer.BodyShape().SetMeasurementLines(null);
                return;
            }
            shapeName = sel.ShapeName;
            minX = sel.BoxMinX; maxX = sel.BoxMaxX;
            minY = sel.BoxMinY; maxY = sel.BoxMaxY;
            minZ = sel.BoxMinZ; maxZ = sel.BoxMaxZ;
            criterion = sel.Criterion;
        }

        if (string.IsNullOrEmpty(shapeName))
        {
            viewer.BodyShape().SetMeasurementLines(null);
            return;
        }

        // Only the four paired Pinch/Bulge criteria use the per-Y-bin pairing this overlay
        // visualizes. For non-pair criteria the user picks a single side per bin and the
        // notion of a "paired width per slice" doesn't apply, so we just clear.
        if (!MeasurementMath.IsPairCriterion(criterion))
        {
            viewer.BodyShape().SetMeasurementLines(null);
            return;
        }

        var positions = viewer.GetShapePositions(shapeName);
        if (positions == null || positions.Length == 0)
        {
            viewer.BodyShape().SetMeasurementLines(null);
            return;
        }

        var stub = new NamedKeyVertex
        {
            ShapeName = shapeName,
            Strategy = KeyVertexStrategy.BoundingBox,
            BoxMinX = minX, BoxMinY = minY, BoxMinZ = minZ,
            BoxMaxX = maxX, BoxMaxY = maxY, BoxMaxZ = maxZ,
            Criterion = criterion,
        };

        // wantPinch and the measure axis (X for the *X family, Z for the *Z front-back family) come
        // from the shared helpers so the overlay's per-bin pairing matches exactly what the resolver
        // would pick for this criterion.
        bool wantPinch = MeasurementMath.IsPairPinch(criterion);
        int measureAxis = MeasurementMath.PinchBulgeMeasureAxis(criterion);
        var snapshot = MeasurementMath.GetPairXBinSnapshot(positions, stub, wantPinch, measureAxis);
        if (snapshot == null)
        {
            viewer.BodyShape().SetMeasurementLines(null);
            return;
        }

        // Colors match the user's spec: white for non-winner bins, cyan for the winner.
        // Slightly brighter cyan than the existing ratio-denominator highlight so the
        // winner reads even against the cluster of white slice lines.
        var white = new OpenTK.Mathematics.Vector3(1.0f, 1.0f, 1.0f);
        var cyan = new OpenTK.Mathematics.Vector3(0.0f, 1.0f, 1.0f);

        // Bulge-bin debug lines aren't named measurements (one per Y-bin of the paired
        // criterion algorithm), so they get null labels — the hover hit-test skips them.
        var segments = new List<(OpenTK.Mathematics.Vector3 A, OpenTK.Mathematics.Vector3 B, OpenTK.Mathematics.Vector3 Color, string? Label)>();
        foreach (var bin in snapshot)
        {
            if (!bin.HasMin || !bin.HasMax) continue;
            if (bin.MinVertexIndex < 0 || bin.MinVertexIndex >= positions.Length) continue;
            if (bin.MaxVertexIndex < 0 || bin.MaxVertexIndex >= positions.Length) continue;
            var a = positions[bin.MinVertexIndex];
            var b = positions[bin.MaxVertexIndex];
            segments.Add((a, b, bin.IsWinner ? cyan : white, null));
        }

        viewer.BodyShape().SetMeasurementLines(segments);
    }

    private void RefreshMeasurementHighlight()
    {
        using var perf = UiPerfTrace.Measure("RefreshMeasurementHighlight");
        var viewer = ActiveViewer;
        if (viewer == null) return;

        // Effective selection: prefer the multi-selection list when populated (driven by the
        // DataGrid's SelectionChanged path); fall back to the single SelectedMeasurement when
        // no SelectionChanged has fired yet (e.g., callers that arrive via the
        // SelectedMeasurement PropertyChanged hook or a viewer-reload path).
        IReadOnlyList<VM_MeasurementDefinition> sels =
            _selectedMeasurements.Count > 0
                ? _selectedMeasurements
                : (SelectedMeasurement != null ? new[] { SelectedMeasurement } : System.Array.Empty<VM_MeasurementDefinition>());

        if (sels.Count == 0)
        {
            viewer.BodyShape().SetMeasurementLines(null);
            viewer.BodyShape().SetMeasurementRegionTint(null);
            return;
        }

        var keyVertsByName = KeyVertices
            .Where(k => !string.IsNullOrEmpty(k.Name))
            .GroupBy(k => k.Name)
            .ToDictionary(g => g.Key, g => g.First().DumpToModel(), StringComparer.Ordinal);

        OpenTK.Mathematics.Vector3? Resolve(string refName)
        {
            if (string.IsNullOrEmpty(refName)) return null;
            if (!keyVertsByName.TryGetValue(refName, out var kv)) return null;
            if (kv == null || string.IsNullOrEmpty(kv.ShapeName)) return null;
            return viewer.TryGetCurrentVertex(kv.ShapeName, kv.VertexIndex, out var p)
                ? (OpenTK.Mathematics.Vector3?)p
                : null;
        }

        // Labeled tuple: each segment carries its parent measurement's name so the hover
        // tooltip in UC_CharacterViewer can identify which line corresponds to which
        // measurement. Especially important when "Show Measurements" or a multi-row
        // Measurements-grid selection puts several lines on screen at once (where the
        // color scheme alone doesn't disambiguate). Per-leg suffixes (e.g. " (numerator)")
        // are appended for ratio / axis decompositions so users can tell which leg of the
        // same measurement they're hovering.
        var segments = new List<(OpenTK.Mathematics.Vector3 A, OpenTK.Mathematics.Vector3 B, OpenTK.Mathematics.Vector3 Color, string? Label)>();

        // Pair equality is unordered: a PointDistance/AxisDistance between (X, Y) measures
        // the same scalar as one between (Y, X). The hover-label cross-reference treats
        // pairs as sets so a ratio's numerator (L_HipSide, R_HipSide) finds a sibling
        // hip_width PointDistance regardless of which way that sibling was authored.
        static bool PairsMatch(string a1, string b1, string a2, string b2)
        {
            if (string.IsNullOrEmpty(a1) || string.IsNullOrEmpty(b1)) return false;
            if (string.IsNullOrEmpty(a2) || string.IsNullOrEmpty(b2)) return false;
            if (string.Equals(a1, a2, StringComparison.Ordinal) && string.Equals(b1, b2, StringComparison.Ordinal)) return true;
            if (string.Equals(a1, b2, StringComparison.Ordinal) && string.Equals(b1, a2, StringComparison.Ordinal)) return true;
            return false;
        }

        // Cross-reference helper for RatioDistance hover labels. Given one of the ratio's
        // pair-and-axis combinations, find a separately-defined single-distance measurement
        // (PointDistance for axis==null, AxisDistance with matching Axis otherwise) whose
        // (V1, V2) matches the same physical scalar.
        // <para>RatioDistance entries are not indexed here. A ratio is a composite of two
        // pairs, not a single pair, so cross-referencing one to another would be misleading
        // ("numerator: some_other_ratio" tells the user nothing about what the line is).
        // Returns null when no sibling matches — caller falls back to the explicit-pair form.</para>
        string? FindMatchingSinglePairMeasurement(string vertexRef1, string vertexRef2, MeasurementAxis? axis)
        {
            if (string.IsNullOrEmpty(vertexRef1) || string.IsNullOrEmpty(vertexRef2)) return null;
            foreach (var m in Measurements)
            {
                if (m == null || string.IsNullOrEmpty(m.Name)) continue;
                if (axis == null)
                {
                    // PointDistance / SignedPointDistance both measure the same 3D magnitude
                    // (signed differs only in sign); treat them as cross-reference siblings so
                    // hover-labels surface either one when the user authored a sibling pair.
                    if (m.Kind != MeasurementKind.PointDistance
                        && m.Kind != MeasurementKind.SignedPointDistance) continue;
                }
                else
                {
                    // AxisDistance / SignedAxisDistance measure the same axis-projected scalar
                    // (signed differs only in sign); same sibling treatment as the point case.
                    if (m.Kind != MeasurementKind.AxisDistance
                        && m.Kind != MeasurementKind.SignedAxisDistance) continue;
                    if (m.Axis != axis.Value) continue;
                }
                if (PairsMatch(m.VertexRefA, m.VertexRefB, vertexRef1, vertexRef2))
                    return m.Name;
            }
            return null;
        }

        // Resolves the text that fills the colon slot in "{ratio_name} (role: <slot>)".
        // - Match found:    returns the matched sibling measurement's name (e.g. "hip_width").
        // - No match found: returns an explicit "V1 to V2" pair, with a trailing ": AXIS"
        //                   suffix when axis is set — so an unmatched X-axis numerator reads
        //                   "(numerator: L_HipSide to R_HipSide: X)" instead of the
        //                   content-free "(numerator)". The pair-only form for axis==null
        //                   stays "(numerator: L_HipSide to R_HipSide)".
        string PairSlot(string vertexRef1, string vertexRef2, MeasurementAxis? axis)
        {
            string? match = FindMatchingSinglePairMeasurement(vertexRef1, vertexRef2, axis);
            if (!string.IsNullOrEmpty(match)) return match;
            string v1 = string.IsNullOrEmpty(vertexRef1) ? "?" : vertexRef1;
            string v2 = string.IsNullOrEmpty(vertexRef2) ? "?" : vertexRef2;
            string pair = $"{v1} to {v2}";
            return axis.HasValue ? $"{pair}: {axis.Value}" : pair;
        }

        // Operand lookup for MeasurementRatio rows (first row wins, like the evaluator): their numerator /
        // denominator are drawn as those rows would be on their own.
        var rowsByName = new Dictionary<string, VM_MeasurementDefinition>(StringComparer.Ordinal);
        var specsByName = new Dictionary<string, MeasurementLineSpec>(StringComparer.Ordinal);
        if (sels.Any(s => s?.Kind == MeasurementKind.MeasurementRatio))
        {
            foreach (var m in Measurements)
            {
                var n = m?.Name?.Trim();
                if (m == null || string.IsNullOrEmpty(n) || rowsByName.ContainsKey(n)) continue;
                rowsByName[n] = m;
                specsByName[n] = LineSpecOf(m);
            }
        }
        float? ValueOf(string measName) => rowsByName.TryGetValue(measName, out var row) ? row.LiveValue : null;
        int AppendGirth(MeasurementLineSpec spec, string? label,
            List<(OpenTK.Mathematics.Vector3 A, OpenTK.Mathematics.Vector3 B, OpenTK.Mathematics.Vector3 Color, string? Label)> segs)
        {
            var resolved = ResolveRegionByName(viewer, spec.RegionRefName);
            return resolved == null ? 0
                : AppendGirthTapeSegments(resolved, viewer.GetShapePositions(resolved.ShapeName),
                    spec.GirthAggregate, spec.GirthStep, label, segs);
        }
        var regionTints = new List<(string Region, OpenTK.Mathematics.Vector3? Color)>();

        foreach (var sel in sels)
        {
            if (sel == null) continue;

            string rawName = string.IsNullOrEmpty(sel.Name) ? "(unnamed)" : sel.Name;

            // Hover labels lead with "what this is, and what it currently reads". The value is
            // appended to the name rather than the end of the label so it stays next to the thing
            // it belongs to, leaving any trailing role qualifier ("(X leg)", "(numerator: ...)")
            // to say which part of a multi-leg decomposition the cursor is actually on. F4 /
            // InvariantCulture deliberately matches the Measurements grid's Live column and the
            // per-condition readout, so the same number is recognisable across all three (and at
            // F2 a value of 1.1362 would render "1.14" yet fail a ">= 1.14" condition).
            // <para>The number is the parent measurement's own scalar, not the length of the leg
            // under the cursor. They coincide for PointDistance and for the leg annotated
            // "measurement axis"; on a ratio's numerator / denominator legs the reported value is
            // the ratio itself, which is what the threshold tests.</para>
            // <para>Null LiveValue (no viewer loaded, or a key vertex that didn't resolve against
            // this mesh) keeps the bare name instead of printing a placeholder.</para>
            string name = sel.LiveValue.HasValue
                ? rawName + " = " + sel.LiveValue.Value.ToString(
                    "F4", System.Globalization.CultureInfo.InvariantCulture)
                : rawName;

            // The selected row itself is resolved from the grid row (not specsByName), so a duplicate-named
            // row still draws its own geometry; only ratio operands go through the by-name lookup.
            AppendMeasurementOverlay(LineSpecOf(sel), name, specsByName, Resolve, PairSlot, AppendGirth,
                spec => CollectMeasurementRegionNames(spec, keyVertsByName),
                ValueOf, sel.Name?.Trim() ?? "", segments, regionTints);
        }

        // Tint every region the selected measurements use. Pushed before the empty-segments early
        // return: a RegionVolume selection has no lines, and the tint is then all there is to see.
        var tint = BuildMeasurementRegionTint(viewer, ResolveRegionsByName(viewer, regionTints.Select(t => t.Region)), regionTints);
        viewer.BodyShape().SetMeasurementRegionTint(tint.Triangles, tint.Ranges);

        if (segments.Count == 0)
        {
            viewer.BodyShape().SetMeasurementLines(null);
            return;
        }

        viewer.BodyShape().SetMeasurementLines(segments);
    }

    /// <summary>The Regions a measurement depends on, deduplicated: a RegionVolume measurement's own
    /// region, plus the region behind any Region-strategy key vertex among its vertex refs. These are
    /// the regions the measurement overlays tint (live viewer and Show Spread).</summary>
    internal static List<string> CollectMeasurementRegionNames(VM_MeasurementDefinition m,
        IReadOnlyDictionary<string, NamedKeyVertex> keyVertsByName)
        => CollectMeasurementRegionNames(LineSpecOf(m), keyVertsByName);

    /// <summary>Spec-based form of <see cref="CollectMeasurementRegionNames(VM_MeasurementDefinition, IReadOnlyDictionary{string, NamedKeyVertex})"/>.
    /// A MeasurementRatio returns none: its operands' regions come from expanding it
    /// (<see cref="AppendMeasurementOverlay"/>).</summary>
    internal static List<string> CollectMeasurementRegionNames(MeasurementLineSpec m,
        IReadOnlyDictionary<string, NamedKeyVertex> keyVertsByName)
    {
        var names = new List<string>();
        if (m.Kind == MeasurementKind.MeasurementRatio) return names; // reads measurements, not regions or key vertices
        if (MeasurementMath.ReadsRegion(m.Kind) && !string.IsNullOrEmpty(m.RegionRefName))
            names.Add(m.RegionRefName);
        foreach (var vref in new[] { m.VertexRefA, m.VertexRefB, m.VertexRefC, m.VertexRefD })
        {
            if (!string.IsNullOrEmpty(vref) && keyVertsByName.TryGetValue(vref, out var kv)
                && kv.Strategy == KeyVertexStrategy.Region && !string.IsNullOrEmpty(kv.RegionRefName))
                names.Add(kv.RegionRefName);
        }
        return names.Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>Resolves the region named <paramref name="regionName"/> (first row wins) through the same sliders-0
    /// cache as the region editor (<see cref="GetOrResolveRegion"/>), so it follows the previewed preset. Null when no
    /// row has that name or it doesn't resolve. Used to draw a Girth's tape path on the live mesh.</summary>
    private RegionVolumeEvaluator.ResolvedRegion? ResolveRegionByName(VM_CharacterViewer viewer, string? regionName)
    {
        regionName = regionName?.Trim() ?? "";
        if (regionName.Length == 0) return null;
        var row = Regions.FirstOrDefault(r => string.Equals(r?.Name?.Trim(), regionName, StringComparison.Ordinal));
        return row == null ? null : GetOrResolveRegion(viewer, row.DumpToModel());
    }

    /// <summary>Live-viewer counterpart of Show Spread's resolved-region snapshot, restricted to
    /// <paramref name="regionNames"/>: each resolved through <see cref="GetOrResolveRegion"/>, keyed by name.</summary>
    private Dictionary<string, RegionVolumeEvaluator.ResolvedRegion> ResolveRegionsByName(VM_CharacterViewer viewer,
        IEnumerable<string> regionNames)
    {
        var resolved = new Dictionary<string, RegionVolumeEvaluator.ResolvedRegion>(StringComparer.Ordinal);
        foreach (var name in regionNames.Distinct(StringComparer.Ordinal))
        {
            if (resolved.ContainsKey(name)) continue;
            var rr = ResolveRegionByName(viewer, name);
            if (rr != null) resolved[name] = rr;
        }
        return resolved;
    }

    /// <summary>Appends the tape-path loop(s) of a Girth measurement on <paramref name="positions"/> (the deformed
    /// mesh of the region's shape) in the primary measurement-line color. Shared by the live overlay and Show
    /// Spread's thumbnails. Returns the number of segments added (0 when the girth doesn't resolve).</summary>
    internal static int AppendGirthTapeSegments(RegionVolumeEvaluator.ResolvedRegion? resolved,
        OpenTK.Mathematics.Vector3[]? positions, GirthAggregate aggregate, float step, string? label,
        List<(OpenTK.Mathematics.Vector3 A, OpenTK.Mathematics.Vector3 B, OpenTK.Mathematics.Vector3 Color, string? Label)> segments)
    {
        if (resolved == null || positions == null) return 0;
        var tape = new OpenTK.Mathematics.Vector3(1.0f, 0.85f, 0.1f); // the primary measurement-line yellow
        int added = 0;
        foreach (var loop in RegionGirthEvaluator.MeasuredLoops(resolved, positions, aggregate, step))
        {
            for (int i = 0; i < loop.Length; i++)
                segments.Add((loop[i], loop[(i + 1) % loop.Length], tape, label));
            added += loop.Length;
        }
        return added;
    }

    /// <summary>Appends <paramref name="regionName"/>'s surface on <paramref name="vm"/>'s current
    /// deformed mesh to <paramref name="tint"/> as interleaved position + flat-normal triangles (the
    /// <see cref="BodyShapeViewerExtension.SetMeasurementRegionTint"/> layout). A valid region contributes its
    /// baked patch (box-clipped, so it matches the measured surface exactly); an invalid one -- a Region
    /// key vertex only needs the member set, not a closed volume -- falls back to the mesh triangles
    /// whose three vertices are all members. The caps are left out: they lie inside the body, and the
    /// tint is depth-tested. Shared by the live viewer and Show Spread's offscreen render thread (it only
    /// reads <paramref name="vm"/> and the immutable resolved regions). Returns false when the region
    /// couldn't be drawn.</summary>
    internal static bool AppendMeasurementRegionTint(VM_CharacterViewer vm,
        IReadOnlyDictionary<string, RegionVolumeEvaluator.ResolvedRegion>? regions, string regionName, List<float> tint)
    {
        if (regions == null || !regions.TryGetValue(regionName, out var rr) || rr == null) return false;
        var deformed = vm.GetShapePositions(rr.ShapeName);
        if (deformed == null || deformed.Length == 0) return false;
        int before = tint.Count;

        void EmitTri(OpenTK.Mathematics.Vector3 a, OpenTK.Mathematics.Vector3 b, OpenTK.Mathematics.Vector3 c)
        {
            var n = OpenTK.Mathematics.Vector3.Cross(b - a, c - a);
            n = n.LengthSquared > 1e-24f ? n.Normalized() : OpenTK.Mathematics.Vector3.UnitY;
            foreach (var p in new[] { a, b, c })
            {
                tint.Add(p.X); tint.Add(p.Y); tint.Add(p.Z);
                tint.Add(n.X); tint.Add(n.Y); tint.Add(n.Z);
            }
        }

        if (rr.IsValid && rr.PatchTriangles.Length >= 3 && rr.Vertices.Length > 0)
        {
            var pos = new OpenTK.Mathematics.Vector3[rr.Vertices.Length];
            for (int i = 0; i < pos.Length; i++) pos[i] = rr.Vertices[i].Evaluate(deformed);
            var tris = rr.PatchTriangles;
            for (int i = 0; i + 2 < tris.Length; i += 3)
                EmitTri(pos[tris[i]], pos[tris[i + 1]], pos[tris[i + 2]]);
        }
        else if (rr.MemberVertexIndices.Length > 0 && vm.GetShapeIndices(rr.ShapeName) is { Length: >= 3 } idx)
        {
            var members = new HashSet<int>(rr.MemberVertexIndices);
            for (int t = 0; t + 2 < idx.Length; t += 3)
            {
                int a = idx[t], b = idx[t + 1], c = idx[t + 2];
                if (a >= deformed.Length || b >= deformed.Length || c >= deformed.Length) continue;
                if (members.Contains(a) && members.Contains(b) && members.Contains(c))
                    EmitTri(deformed[a], deformed[b], deformed[c]);
            }
        }
        return tint.Count > before;
    }

    /// <summary>Endpoints and axes of one measurement, as <see cref="AppendMeasurementLineSegments"/>
    /// needs them. Mirrors <see cref="VM_MeasurementDefinition"/>'s fields positionally (unlike
    /// <see cref="VM_MeasurementDefinition.DumpToModel"/>, which drops empty refs and so shifts
    /// indices), so the live overlay and Show Spread's offscreen overlay read identical inputs.</summary>
    internal readonly record struct MeasurementLineSpec(
        MeasurementKind Kind, string VertexRefA, string VertexRefB, string VertexRefC, string VertexRefD,
        MeasurementAxis Axis, MeasurementAxis? NumeratorAxis, MeasurementAxis? DenominatorAxis,
        MeasurementAxis? AngleViewAxis = null,
        string RegionRefName = "", GirthAggregate GirthAggregate = GirthAggregate.Max, float GirthStep = 1.0f,
        string MeasurementRefA = "", string MeasurementRefB = "");

    /// <summary>The <see cref="MeasurementLineSpec"/> of a grid row (positional, see the record's remarks).</summary>
    internal static MeasurementLineSpec LineSpecOf(VM_MeasurementDefinition m) => new(
        m.Kind, m.VertexRefA ?? "", m.VertexRefB ?? "", m.VertexRefC ?? "", m.VertexRefD ?? "",
        m.Axis, m.NumeratorAxis, m.DenominatorAxis, m.AngleViewAxis,
        m.RegionRefName?.Trim() ?? "", m.GirthAggregate, m.GirthStep,
        m.MeasurementRefA?.Trim() ?? "", m.MeasurementRefB?.Trim() ?? "");

    /// <summary>Color of everything drawn for a measurement ratio's numerator (lines and region tint): the
    /// primary measurement-line yellow, so a ratio reads like a RatioDistance (yellow over cyan).</summary>
    internal static readonly OpenTK.Mathematics.Vector3 RatioNumeratorColor = new(1.0f, 0.85f, 0.1f);
    /// <summary>Color of everything drawn for a measurement ratio's denominator: the secondary cyan.</summary>
    internal static readonly OpenTK.Mathematics.Vector3 RatioDenominatorColor = new(0.1f, 0.85f, 1.0f);

    /// <summary>Appends everything that depicts one measurement: its lines (<see cref="AppendMeasurementLineSegments"/>),
    /// a Girth's tape path (<paramref name="appendGirth"/>), and the regions it uses as tint requests. A
    /// <see cref="MeasurementKind.MeasurementRatio"/> has no geometry of its own, so it is drawn as its operands, each
    /// the way it would be drawn on its own (a distance as its line, a RegionVolume as its region tint, a Girth as its
    /// tape...), everything from the numerator in <see cref="RatioNumeratorColor"/> and from the denominator in
    /// <see cref="RatioDenominatorColor"/>. A ratio operand that is itself a ratio is expanded the same way; the
    /// outermost ratio's colors win, and a cycle stops at the first repeat. Shared by the live viewer overlay and
    /// Show Spread / Annotation Panel thumbnails so all of them draw a ratio identically.
    /// <para><paramref name="specsByName"/> resolves operands by name (first row wins, like the evaluator);
    /// <paramref name="valueOf"/> (optional) appends an operand's value to its hover label; tint requests carry
    /// null for "the default tint color" and an explicit color for ratio operands.</para></summary>
    internal static void AppendMeasurementOverlay(
        MeasurementLineSpec spec,
        string label,
        IReadOnlyDictionary<string, MeasurementLineSpec> specsByName,
        Func<string, OpenTK.Mathematics.Vector3?> resolve,
        Func<string, string, MeasurementAxis?, string> pairSlot,
        Func<MeasurementLineSpec, string?, List<(OpenTK.Mathematics.Vector3 A, OpenTK.Mathematics.Vector3 B, OpenTK.Mathematics.Vector3 Color, string? Label)>, int>? appendGirth,
        Func<MeasurementLineSpec, IReadOnlyList<string>> regionNamesOf,
        Func<string, float?>? valueOf,
        string measurementName,
        List<(OpenTK.Mathematics.Vector3 A, OpenTK.Mathematics.Vector3 B, OpenTK.Mathematics.Vector3 Color, string? Label)> segments,
        List<(string Region, OpenTK.Mathematics.Vector3? Color)> regionTints)
    {
        AppendMeasurementOverlayCore(spec, label, specsByName, resolve, pairSlot, appendGirth, regionNamesOf, valueOf,
            measurementName, segments, regionTints, null, new HashSet<string>(StringComparer.Ordinal));
    }

    private static void AppendMeasurementOverlayCore(
        MeasurementLineSpec spec,
        string label,
        IReadOnlyDictionary<string, MeasurementLineSpec> specsByName,
        Func<string, OpenTK.Mathematics.Vector3?> resolve,
        Func<string, string, MeasurementAxis?, string> pairSlot,
        Func<MeasurementLineSpec, string?, List<(OpenTK.Mathematics.Vector3 A, OpenTK.Mathematics.Vector3 B, OpenTK.Mathematics.Vector3 Color, string? Label)>, int>? appendGirth,
        Func<MeasurementLineSpec, IReadOnlyList<string>> regionNamesOf,
        Func<string, float?>? valueOf,
        string measurementName,
        List<(OpenTK.Mathematics.Vector3 A, OpenTK.Mathematics.Vector3 B, OpenTK.Mathematics.Vector3 Color, string? Label)> segments,
        List<(string Region, OpenTK.Mathematics.Vector3? Color)> regionTints,
        OpenTK.Mathematics.Vector3? roleColor,
        HashSet<string> visiting)
    {
        if (spec.Kind != MeasurementKind.MeasurementRatio)
        {
            int start = segments.Count;
            AppendMeasurementLineSegments(spec, label, resolve, pairSlot, segments);
            if (spec.Kind == MeasurementKind.Girth) appendGirth?.Invoke(spec, label + " (tape path)", segments);
            if (roleColor.HasValue)
            {
                // Inside a ratio: the operand's own primary / secondary colors become the role color. The
                // white / grey / orange helper legs (axis decomposition, angle marker) keep theirs as context.
                var primary = RatioNumeratorColor;
                var secondary = RatioDenominatorColor;
                for (int i = start; i < segments.Count; i++)
                {
                    var s = segments[i];
                    if (s.Color == primary || s.Color == secondary)
                        segments[i] = (s.A, s.B, roleColor.Value, s.Label);
                }
            }
            foreach (var region in regionNamesOf(spec))
                regionTints.Add((region, roleColor));
            return;
        }

        if (!string.IsNullOrEmpty(measurementName) && !visiting.Add(measurementName)) return; // cycle
        void Operand(string opName, string role, OpenTK.Mathematics.Vector3 color)
        {
            if (string.IsNullOrEmpty(opName) || !specsByName.TryGetValue(opName, out var opSpec)) return;
            float? v = valueOf?.Invoke(opName);
            string opLabel = v.HasValue
                ? opName + " = " + v.Value.ToString("F4", System.Globalization.CultureInfo.InvariantCulture)
                : opName;
            AppendMeasurementOverlayCore(opSpec, $"{label} ({role}: {opLabel})", specsByName, resolve, pairSlot,
                appendGirth, regionNamesOf, valueOf, opName, segments, regionTints, roleColor ?? color, visiting);
        }
        Operand(spec.MeasurementRefA, "numerator", RatioNumeratorColor);
        Operand(spec.MeasurementRefB, "denominator", RatioDenominatorColor);
        if (!string.IsNullOrEmpty(measurementName)) visiting.Remove(measurementName);
    }

    /// <summary>Builds the measurement-region tint for <paramref name="regionTints"/> on <paramref name="vm"/>'s
    /// current mesh: each distinct (region, color) once, with per-range colors when any request carries an explicit
    /// color (null = <see cref="BodyShapeViewerExtension.MeasurementRegionDefaultColor"/>). Returns the interleaved
    /// triangles and the color ranges (null when every request uses the default color) for
    /// <see cref="BodyShapeViewerExtension.SetMeasurementRegionTint"/>. <paramref name="tintResults"/> (optional) receives
    /// "name=ok" / "name=UNRESOLVED" per request for diagnostics.</summary>
    internal static (List<float> Triangles, List<(int FirstVertex, int VertexCount, OpenTK.Mathematics.Vector3 Color)>? Ranges)
        BuildMeasurementRegionTint(VM_CharacterViewer vm,
            IReadOnlyDictionary<string, RegionVolumeEvaluator.ResolvedRegion>? regions,
            IEnumerable<(string Region, OpenTK.Mathematics.Vector3? Color)> regionTints,
            List<string>? tintResults = null)
    {
        var tint = new List<float>();
        var ranges = new List<(int, int, OpenTK.Mathematics.Vector3)>();
        bool anyExplicit = false;
        var seen = new HashSet<(string, OpenTK.Mathematics.Vector3?)>();
        foreach (var (region, color) in regionTints)
        {
            if (string.IsNullOrEmpty(region) || !seen.Add((region, color))) continue;
            anyExplicit |= color.HasValue;
            int before = tint.Count;
            bool ok = AppendMeasurementRegionTint(vm, regions, region, tint);
            tintResults?.Add(region + (ok ? "=ok" : "=UNRESOLVED"));
            if (tint.Count > before)
                ranges.Add((before / 6, (tint.Count - before) / 6, color ?? vm.BodyShape().MeasurementRegionDefaultColor));
        }
        return (tint, anyExplicit ? ranges : null);
    }

    /// <summary>Appends the marker that shows which angle an <see cref="MeasurementKind.Angle"/> measures:
    /// a white guide continuing line A->B's direction from the pivot C (the "straight on" reference --
    /// the value is the angle between the two directions, so with B = C it is the turn away from
    /// straight, not the inner angle between the arms), and an orange arc from that guide to line
    /// C->D. Both lie in the measured plane through the pivot: the directions are projected like
    /// <see cref="MeasurementMath.AngleBetween"/> does (view axis component dropped), so looking along
    /// the view axis shows the arc at its true size. Radius is a third of the shorter line, clamped to
    /// 1.5..5 units. Nothing is drawn when a projected direction is degenerate.</summary>
    public static void AppendAngleMarker(
        OpenTK.Mathematics.Vector3 a, OpenTK.Mathematics.Vector3 b,
        OpenTK.Mathematics.Vector3 c, OpenTK.Mathematics.Vector3 d,
        MeasurementAxis? viewAxis, string name,
        List<(OpenTK.Mathematics.Vector3 A, OpenTK.Mathematics.Vector3 B, OpenTK.Mathematics.Vector3 Color, string? Label)> segments)
    {
        static OpenTK.Mathematics.Vector3 Project(OpenTK.Mathematics.Vector3 v, MeasurementAxis? axis)
        {
            switch (axis)
            {
                case MeasurementAxis.X: v.X = 0f; break;
                case MeasurementAxis.Y: v.Y = 0f; break;
                case MeasurementAxis.Z: v.Z = 0f; break;
            }
            return v;
        }

        var u = Project(b - a, viewAxis);
        var v = Project(d - c, viewAxis);
        if (u.LengthSquared < 1e-12f || v.LengthSquared < 1e-12f) return;
        float theta = MeasurementMath.AngleBetween(u, v, null) ?? 0f;
        float radius = Math.Clamp(Math.Min(u.Length, v.Length) / 3f, 1.5f, 5f);

        // In-plane basis: e1 along u, e2 perpendicular to it toward v. For (anti)parallel directions,
        // any perpendicular in the measured plane will do.
        var e1 = u.Normalized();
        var e2 = v - OpenTK.Mathematics.Vector3.Dot(v, e1) * e1;
        if (e2.LengthSquared < 1e-10f)
        {
            var planeNormal = viewAxis switch
            {
                MeasurementAxis.X => OpenTK.Mathematics.Vector3.UnitX,
                MeasurementAxis.Y => OpenTK.Mathematics.Vector3.UnitY,
                MeasurementAxis.Z => OpenTK.Mathematics.Vector3.UnitZ,
                _ => Math.Abs(e1.Y) < 0.9f ? OpenTK.Mathematics.Vector3.UnitY : OpenTK.Mathematics.Vector3.UnitX,
            };
            e2 = OpenTK.Mathematics.Vector3.Cross(planeNormal, e1);
            if (e2.LengthSquared < 1e-10f) return;
        }
        e2.Normalize();

        var guide = new OpenTK.Mathematics.Vector3(1f, 1f, 1f);
        var arcColor = new OpenTK.Mathematics.Vector3(1.0f, 0.45f, 0.1f);
        string view = viewAxis switch
        {
            MeasurementAxis.X => "side view",
            MeasurementAxis.Y => "top view",
            MeasurementAxis.Z => "front view",
            _ => "3D",
        };
        string label = $"{name} (angle {theta:F1} deg, {view}: from A-B's direction to C-D)";

        segments.Add((c, c + e1 * radius * 1.6f, guide, $"{name} (A-B direction continued)"));
        float rad = theta * (float)Math.PI / 180f;
        int steps = Math.Max(4, (int)Math.Ceiling(theta / 6f));
        var prev = c + e1 * radius;
        for (int i = 1; i <= steps; i++)
        {
            float t = rad * i / steps;
            var next = c + (e1 * (float)Math.Cos(t) + e2 * (float)Math.Sin(t)) * radius;
            segments.Add((prev, next, arcColor, label));
            prev = next;
        }
    }

    /// <summary>Appends the overlay line segments that depict one measurement: the A-B pair (or its
    /// axis-aligned legs for AxisDistance / an axis-locked ratio numerator) and, for RatioDistance, the
    /// C-D denominator pair. Shared by the live viewer overlay (<see cref="RefreshMeasurementHighlight"/>)
    /// and Show Spread's offscreen thumbnails so both draw the same geometry in the same colors.
    /// <paramref name="resolve"/> maps a key-vertex name to its position on the mesh being drawn (null
    /// when unresolved: that pair is skipped); <paramref name="name"/> and <paramref name="pairSlot"/>
    /// only feed the hover labels.</summary>
    internal static void AppendMeasurementLineSegments(
        MeasurementLineSpec sel,
        string name,
        Func<string, OpenTK.Mathematics.Vector3?> resolve,
        Func<string, string, MeasurementAxis?, string> pairSlot,
        List<(OpenTK.Mathematics.Vector3 A, OpenTK.Mathematics.Vector3 B, OpenTK.Mathematics.Vector3 Color, string? Label)> segments)
    {
        // Yellow for the primary pair, cyan for the ratio denominator pair. For AxisDistance
        // the three axis-aligned legs use: yellow (the measurement axis), white (the two
        // secondary axes), and grey (the A-B hypotenuse) — white/grey stand in for the
        // originally-planned dashed styling so the renderer can stay on flat-color lines.
        // The same color scheme is reused for every selected measurement; with multi-selection
        // the legend stays "yellow = numerator, cyan = denominator" regardless of which
        // measurement a given leg belongs to.
        var primary = new OpenTK.Mathematics.Vector3(1.0f, 0.85f, 0.1f);
        var secondary = new OpenTK.Mathematics.Vector3(0.1f, 0.85f, 1.0f);
        var axisSecondary = new OpenTK.Mathematics.Vector3(1.0f, 1.0f, 1.0f);
        var axisHypotenuse = new OpenTK.Mathematics.Vector3(0.5f, 0.5f, 0.5f);

        // Axis-aligned leg from a to a + projection of (b - a) onto the named axis. Length
        // equals |b - a| on that axis (matches MeasurementMath.AxisOrLength). Inline so the
        // visualization code can mirror the metric for both AxisDistance and the
        // axis-projected RatioDistance pairs.
        static OpenTK.Mathematics.Vector3 AxisLegEnd(OpenTK.Mathematics.Vector3 av,
            OpenTK.Mathematics.Vector3 bv, MeasurementAxis axis) => axis switch
        {
            MeasurementAxis.X => new OpenTK.Mathematics.Vector3(bv.X, av.Y, av.Z),
            MeasurementAxis.Y => new OpenTK.Mathematics.Vector3(av.X, bv.Y, av.Z),
            MeasurementAxis.Z => new OpenTK.Mathematics.Vector3(av.X, av.Y, bv.Z),
            _ => bv,
        };

        // A MeasurementRatio reads other measurements, not key vertices: it has no line of its own, and any
        // vertex refs left on the row from an earlier kind must not draw one.
        if (sel.Kind == MeasurementKind.MeasurementRatio) return;
        // Likewise a Girth reads a region (shown by the tint): stale vertex refs must not draw a line.
        if (sel.Kind == MeasurementKind.Girth) return;

        var a = resolve(sel.VertexRefA);
        var b = resolve(sel.VertexRefB);
        if (a.HasValue && b.HasValue)
        {
            if (sel.Kind == MeasurementKind.AxisDistance || sel.Kind == MeasurementKind.SignedAxisDistance)
            {
                // Decompose B-A into three axis-aligned legs walking A → P1 → P2 → B along
                // X, then Y, then Z. The leg matching the measurement axis takes the primary
                // (yellow) color; the other two take secondary (white). Zero-length legs are
                // skipped. SignedAxisDistance shares this visualization with AxisDistance —
                // the sign lives in the scalar value, not the geometry.
                // <para>The full A-B hypotenuse line is intentionally NOT drawn for
                // AxisDistance: it represents a 3D length that the measurement doesn't
                // actually evaluate (only the axis-projected leg matters), so showing it
                // visually invites confusion about what the threshold tests against. The
                // colored legs are sufficient to convey both the pair and the axis;
                // unlike the RatioDistance branches we don't need the grey reference
                // line as visual context for a non-evaluated denominator pair.</para>
                var av = a.Value;
                var bv = b.Value;
                var p1 = new OpenTK.Mathematics.Vector3(bv.X, av.Y, av.Z); // after X leg
                var p2 = new OpenTK.Mathematics.Vector3(bv.X, bv.Y, av.Z); // after Y leg

                var xColor = sel.Axis == MeasurementAxis.X ? primary : axisSecondary;
                var yColor = sel.Axis == MeasurementAxis.Y ? primary : axisSecondary;
                var zColor = sel.Axis == MeasurementAxis.Z ? primary : axisSecondary;

                // Label format: "{name} (role qualifier)". Name leads so the parent
                // measurement is identifiable at a glance; role describes which leg of
                // the decomposition the cursor is on. The axis matching sel.Axis is
                // annotated as "measurement axis" so the user can tell which leg
                // actually contributes to the threshold. AxisDistance doesn't get a
                // cross-reference colon because it's a single measurement, not a
                // composite — the parent name alone identifies it.
                if (av.X != bv.X) segments.Add((av, p1, xColor, $"{name} (X leg{(sel.Axis == MeasurementAxis.X ? " — measurement axis" : "")})"));
                if (av.Y != bv.Y) segments.Add((p1, p2, yColor, $"{name} (Y leg{(sel.Axis == MeasurementAxis.Y ? " — measurement axis" : "")})"));
                if (av.Z != bv.Z) segments.Add((p2, bv, zColor, $"{name} (Z leg{(sel.Axis == MeasurementAxis.Z ? " — measurement axis" : "")})"));
            }
            else if (sel.Kind == MeasurementKind.RatioDistance && sel.NumeratorAxis.HasValue)
            {
                // RatioDistance numerator pair (A,B) is being reduced along a single axis
                // via NumeratorAxis. Draw only the axis-projected leg in the primary
                // color — its length equals the actual scalar being fed into the ratio.
                // The grey A→B hypotenuse was previously also drawn as a visual reference
                // for where A and B sit, but per user feedback it's omitted for axis-
                // locked pairs: the hypotenuse represents a 3D length the ratio doesn't
                // evaluate, and seeing it invites the same "wait, which one IS the
                // measurement?" confusion that motivated the original axis-projected
                // branch in the first place.
                var legEnd = AxisLegEnd(a.Value, b.Value, sel.NumeratorAxis.Value);
                segments.Add((a.Value, legEnd, primary,
                    $"{name} (numerator: {pairSlot(sel.VertexRefA, sel.VertexRefB, sel.NumeratorAxis)})"));
            }
            else
            {
                if (sel.Kind == MeasurementKind.RatioDistance)
                {
                    // No NumeratorAxis: the ratio uses the full 3D length, so the single
                    // line drawn IS the numerator's contribution. Cross-references a
                    // sibling PointDistance with the same pair (axis=null).
                    segments.Add((a.Value, b.Value, primary,
                        $"{name} (numerator: {pairSlot(sel.VertexRefA, sel.VertexRefB, null)})"));
                }
                else if (sel.Kind == MeasurementKind.Angle)
                {
                    // Angle: the two lines whose directions are compared, A->B yellow and C->D cyan
                    // (below). Drawn as the real 3D lines even when the angle is taken in a
                    // projected view; looking along the view axis shows the measured angle.
                    segments.Add((a.Value, b.Value, primary, $"{name} (line A-B)"));
                }
                else
                {
                    // PointDistance / SignedPointDistance: only one segment per measurement,
                    // name alone suffices. SignedPointDistance shares this rendering with
                    // PointDistance — the sign lives in the scalar value, not the geometry.
                    segments.Add((a.Value, b.Value, primary, name));
                }
            }
        }

        if (sel.Kind == MeasurementKind.Angle)
        {
            var c = resolve(sel.VertexRefC);
            var d = resolve(sel.VertexRefD);
            if (c.HasValue && d.HasValue) segments.Add((c.Value, d.Value, secondary, $"{name} (line C-D)"));
            if (a.HasValue && b.HasValue && c.HasValue && d.HasValue)
                AppendAngleMarker(a.Value, b.Value, c.Value, d.Value, sel.AngleViewAxis, name, segments);
        }

        if (sel.Kind == MeasurementKind.RatioDistance)
        {
            var c = resolve(sel.VertexRefC);
            var d = resolve(sel.VertexRefD);
            if (c.HasValue && d.HasValue)
            {
                if (sel.DenominatorAxis.HasValue)
                {
                    // Symmetric treatment to the axis-locked numerator branch above:
                    // only the cyan axis-projected leg is drawn (its length is the actual
                    // denominator scalar). The C→D hypotenuse is suppressed for the same
                    // reason — it represents a 3D length the ratio doesn't evaluate.
                    var legEnd = AxisLegEnd(c.Value, d.Value, sel.DenominatorAxis.Value);
                    segments.Add((c.Value, legEnd, secondary,
                        $"{name} (denominator: {pairSlot(sel.VertexRefC, sel.VertexRefD, sel.DenominatorAxis)})"));
                }
                else
                {
                    segments.Add((c.Value, d.Value, secondary,
                        $"{name} (denominator: {pairSlot(sel.VertexRefC, sel.VertexRefD, null)})"));
                }
            }
        }
    }

    /// <summary>Dumps the Measurements grid to a CSV file via the standard save dialog.
    /// Includes the LiveValue column so the snapshot captures what's currently evaluated
    /// against the loaded mesh; developer-only convenience, not exposed in the UI beyond
    /// the Ctrl+Shift+S keybinding (bound on the Measurements, Preview, and Match Presets
    /// tabs — all three operate on whichever preset+weight is currently loaded in the
    /// viewer, so they all share this single command).
    /// <para>Default filename is <c>{PresetLabel}_w{Weight}_Measurements.csv</c>,
    /// matching the convention used in the calibration reference set. Falls back to
    /// <c>measurements.csv</c> when no preset is selected (e.g. user invokes the shortcut
    /// before loading anything).</para></summary>
    private void SaveMeasurementsToCsvFile()
    {
        if (Measurements.Count == 0) return;

        string defaultName;
        var preset = _parent?.SelectedPreset;
        if (preset != null && !string.IsNullOrWhiteSpace(preset.Label))
        {
            // Spaces are kept as-is in reference filenames (see Round 2's "Fighter3BA"
            // vs "Different Bodies - Petite to BBW"); only sanitize characters Windows
            // outright bans in filenames. Falling back to '_' for those keeps the result
            // copy-pasteable into a directory listing.
            string label = preset.Label.Trim();
            foreach (char ch in System.IO.Path.GetInvalidFileNameChars())
            {
                label = label.Replace(ch, '_');
            }
            int weight = _parent!.PreviewWeight;
            defaultName = $"{label}_w{weight}_Measurements.csv";
        }
        else
        {
            defaultName = "measurements.csv";
        }

        if (!IO_Aux.SelectFileSave("", "CSV files (*.csv)|*.csv|All files (*.*)|*.*",
                ".csv", "Save Measurements as CSV", out string path, defaultName))
        {
            return;
        }
        try
        {
            var sb = new System.Text.StringBuilder();
            AppendMeasurementsTable(sb, ',', quoteCsv: true);
            System.IO.File.WriteAllText(path, sb.ToString(), new System.Text.UTF8Encoding(false));
            _parent?.Logger?.LogMessage("BodyTypeProfile: exported " + Measurements.Count
                + " measurement(s) of profile '" + Name + "' to " + path);
        }
        catch (Exception ex)
        {
            _parent?.Logger?.LogError("SaveMeasurementsToCsvFile failed: " + ex.Message);
        }
    }

    /// <summary>Cumulative variant of <see cref="SaveMeasurementsToCsvFile"/>: drives a
    /// scan across every (preset, gender, weight) target for this profile and writes one
    /// row per slice. Reuses the shared <see cref="MeasurementCache"/>, so when the cache
    /// is already complete + fresh the "scan" is the all-hit fast path (no mesh work).
    /// Columns: PresetLabel, Gender, Weight, TopologyMismatch, one column per measurement
    /// in this profile's definition list (empty when the evaluator failed for that slice).
    /// Bound to Ctrl+Alt+Shift+S on the Measurements tab.</summary>
    private async System.Threading.Tasks.Task SaveAllMeasurementsToCsvAsync()
    {
        if (Measurements.Count == 0) return;
        if (_parent == null || _parent.IsScanning) return;
        if (!ReferenceEquals(_parent.SelectedProfile, this)) return;

        // Sanitize the profile name the same way the per-slice CSV does, then suffix
        // _AllMeasurements so the cumulative export is distinct from the per-slice one.
        string label = (Name ?? "Profile").Trim();
        if (label.Length == 0) label = "Profile";
        foreach (char ch in System.IO.Path.GetInvalidFileNameChars())
        {
            label = label.Replace(ch, '_');
        }
        string defaultName = $"{label}_AllMeasurements.csv";

        if (!IO_Aux.SelectFileSave("", "CSV files (*.csv)|*.csv|All files (*.*)|*.*",
                ".csv", "Save Cumulative Measurements as CSV", out string path, defaultName))
        {
            return;
        }

        // Ensure the cache is populated for every (preset, weight) target. RunScanAsync
        // already handles the empty/partial/stale cases and short-circuits when nothing
        // needs to be scanned, so calling it unconditionally is the simplest contract.
        try
        {
            await _parent.RunScanAsync();
        }
        catch (Exception ex)
        {
            _parent?.Logger?.LogError("SaveAllMeasurementsToCsvAsync: scan failed: " + ExceptionLogger.GetExceptionStack(ex));
            return;
        }

        if (MeasurementCache.Count == 0)
        {
            _parent?.Logger?.LogMessage("BodyTypeProfile: cumulative measurements export aborted — no presets matched this profile's body type.");
            return;
        }

        try
        {
            var sb = new System.Text.StringBuilder();
            AppendCumulativeMeasurementsTable(sb, ',', quoteCsv: true);
            System.IO.File.WriteAllText(path, sb.ToString(), new System.Text.UTF8Encoding(false));
            _parent?.Logger?.LogMessage("BodyTypeProfile: exported cumulative measurements ("
                + MeasurementCache.Count + " slice(s), " + Measurements.Count
                + " measurement(s)) of profile '" + Name + "' to " + path);
        }
        catch (Exception ex)
        {
            _parent?.Logger?.LogError("SaveAllMeasurementsToCsvAsync: write failed: " + ExceptionLogger.GetExceptionStack(ex));
        }
    }

    /// <summary>Bulk variant of the per-row "H" histogram export: prompts for a folder,
    /// drives a scan if the cache is stale or empty (mirroring the per-row gate), then
    /// writes one CSV per measurement using the same column layout as the in-window
    /// Save CSV button. Bound to Ctrl+Shift+H on the Measurements tab.
    /// <para>Each per-measurement histogram is computed via <see cref="VM_MeasurementHistogram"/>
    /// so the binning is byte-identical to what the user would see opening the window
    /// individually (including using the persisted bin count when the "Persist" toggle
    /// is on). Measurements that evaluate to null on every cache entry are skipped with
    /// a logged count rather than producing empty CSVs.</para>
    /// <para>Filename convention: <c>{ProfileName}_{MeasurementName}_histogram.csv</c>,
    /// sanitized via <see cref="VM_MeasurementHistogram.SanitizeForFileName"/>. The CSV
    /// format itself (BinIndex, BinStart, BinEnd, Count) is the same single source of
    /// truth used by the per-window save (<see cref="VM_MeasurementHistogram.BuildHistogramCsv"/>).
    /// </para></summary>
    private async System.Threading.Tasks.Task SaveAllMeasurementHistogramsToCsvAsync()
    {
        if (Measurements.Count == 0) return;
        if (_parent == null || _parent.IsScanning) return;
        if (!ReferenceEquals(_parent.SelectedProfile, this)) return;

        // Prompt up front rather than after the scan, so the user can cancel without
        // paying the scan cost when they realize they don't have a target folder ready.
        if (!IO_Aux.SelectFolder("", out string folder))
        {
            return;
        }

        try
        {
            await _parent.RunScanAsync();
        }
        catch (Exception ex)
        {
            _parent?.Logger?.LogError("SaveAllMeasurementHistogramsToCsvAsync: scan failed: " + ExceptionLogger.GetExceptionStack(ex));
            return;
        }

        if (MeasurementCache.Count == 0)
        {
            _parent?.Logger?.LogMessage("BodyTypeProfile: histogram bulk export aborted — no presets matched this profile's body type.");
            return;
        }

        int saved = 0;
        int skipped = 0;
        int writeFailed = 0;
        // Snapshot the Measurements list so a mid-iteration edit (the user clicking X
        // on a row while a long bulk-export runs) doesn't throw a "collection modified"
        // mid-loop. Unlikely with the IsScanning gate keeping the UI quiet, but cheap
        // insurance.
        foreach (var def in Measurements.ToList())
        {
            if (def == null || string.IsNullOrEmpty(def.Name?.Trim()))
            {
                skipped++;
                continue;
            }

            try
            {
                var vm = new VM_MeasurementHistogram(this, def);
                if (vm.TotalSamples == 0 || vm.Bins.Count == 0)
                {
                    // Measurement is defined but cached as null for every (preset, weight)
                    // — probably broken vertex refs. Skip silently; the row's individual
                    // H button surfaces the diagnosis dialog when the user investigates.
                    skipped++;
                    continue;
                }

                string filename = vm.DefaultCsvFileName;
                string path = System.IO.Path.Combine(folder, filename);
                System.IO.File.WriteAllText(path,
                    VM_MeasurementHistogram.BuildHistogramCsv(vm.Bins),
                    new System.Text.UTF8Encoding(false));
                saved++;
            }
            catch (Exception ex)
            {
                _parent?.Logger?.LogError($"SaveAllMeasurementHistogramsToCsvAsync: '{def.Name}' failed: {ExceptionLogger.GetExceptionStack(ex)}");
                writeFailed++;
            }
        }

        _parent?.Logger?.LogMessage($"BodyTypeProfile: exported {saved} histogram CSV(s) to {folder}"
            + (skipped > 0 ? $" (skipped {skipped} with no samples)" : "")
            + (writeFailed > 0 ? $" — {writeFailed} write failure(s), see log" : "")
            + ".");
    }

    /// <summary>Drives a scan to refresh <see cref="ScanResults"/> against the current
    /// rules, then writes one CSV row per (descriptor, preset, gender, weight) match.
    /// Long format keeps the file easy to pivot in Excel: filter by Category/Value to see
    /// which slices fired a given descriptor; group by Preset/Weight to see what each slice
    /// was labeled. Bound to Ctrl+Alt+Shift+S on the Match Presets tab.</summary>
    private async System.Threading.Tasks.Task SaveDescriptorMatchesToCsvAsync()
    {
        if (Rules.Count == 0) return;
        if (_parent == null || _parent.IsScanning) return;
        if (!ReferenceEquals(_parent.SelectedProfile, this)) return;

        string label = (Name ?? "Profile").Trim();
        if (label.Length == 0) label = "Profile";
        foreach (char ch in System.IO.Path.GetInvalidFileNameChars())
        {
            label = label.Replace(ch, '_');
        }
        string defaultName = $"{label}_DescriptorMatches.csv";

        if (!IO_Aux.SelectFileSave("", "CSV files (*.csv)|*.csv|All files (*.*)|*.*",
                ".csv", "Save Descriptor Matches as CSV", out string path, defaultName))
        {
            return;
        }

        try
        {
            await _parent.RunScanAsync();
        }
        catch (Exception ex)
        {
            _parent?.Logger?.LogError("SaveDescriptorMatchesToCsvAsync: scan failed: " + ExceptionLogger.GetExceptionStack(ex));
            return;
        }

        if (ScanResults.Count == 0)
        {
            _parent?.Logger?.LogMessage("BodyTypeProfile: descriptor-matches export aborted — no scan results to dump.");
            return;
        }

        try
        {
            var sb = new System.Text.StringBuilder();
            int rowCount = AppendDescriptorMatchesTable(sb, ',', quoteCsv: true);
            System.IO.File.WriteAllText(path, sb.ToString(), new System.Text.UTF8Encoding(false));
            _parent?.Logger?.LogMessage("BodyTypeProfile: exported " + rowCount
                + " descriptor match row(s) for profile '" + Name + "' to " + path);
        }
        catch (Exception ex)
        {
            _parent?.Logger?.LogError("SaveDescriptorMatchesToCsvAsync: write failed: " + ExceptionLogger.GetExceptionStack(ex));
        }
    }

    /// <summary>Builds the cumulative-measurements table into <paramref name="sb"/>.
    /// One header row plus one data row per cache entry. Measurement columns follow
    /// the order in <see cref="Measurements"/> (first occurrence wins on duplicate
    /// names — matches the evaluator's first-wins policy). Missing/failed values
    /// render as empty cells so the CSV remains tabular.</summary>
    private void AppendCumulativeMeasurementsTable(System.Text.StringBuilder sb, char separator, bool quoteCsv)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;

        var measurementColumns = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in Measurements)
        {
            var n = m?.Name?.Trim() ?? "";
            if (string.IsNullOrEmpty(n)) continue;
            if (!seen.Add(n)) continue;
            measurementColumns.Add(n);
        }

        var headers = new List<string> { "PresetLabel", "Gender", "Weight", "TopologyMismatch" };
        headers.AddRange(measurementColumns);
        AppendRow(sb, separator, quoteCsv, headers.ToArray());

        var ordered = MeasurementCache
            .OrderBy(kv => kv.Key.Gender)
            .ThenBy(kv => kv.Key.PresetLabel, StringComparer.OrdinalIgnoreCase)
            .ThenBy(kv => kv.Key.Weight);

        foreach (var kv in ordered)
        {
            var row = new List<string>(headers.Count)
            {
                kv.Key.PresetLabel ?? "",
                kv.Key.Gender.ToString(),
                kv.Key.Weight.ToString(inv),
                kv.Value.TopologyMismatch ? "true" : "false",
            };
            foreach (var name in measurementColumns)
            {
                if (kv.Value.Measurements.TryGetValue(name, out var v) && v.HasValue)
                    row.Add(v.Value.ToString("F4", inv));
                else
                    row.Add("");
            }
            AppendRow(sb, separator, quoteCsv, row.ToArray());
        }
    }

    /// <summary>Builds the descriptor-matches long-format table into <paramref name="sb"/>.
    /// Returns the number of data rows written (excluding the header) so the caller can
    /// log a meaningful count. Sort order keeps related rows together: Category, Value,
    /// then by Gender / Preset / Weight. Slices with zero matches contribute zero rows;
    /// they aren't represented in the file.</summary>
    private int AppendDescriptorMatchesTable(System.Text.StringBuilder sb, char separator, bool quoteCsv)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        string[] headers = { "Category", "Value", "PresetLabel", "Gender", "Weight" };
        AppendRow(sb, separator, quoteCsv, headers);

        // Flatten ScanResults → (descriptor, slice) tuples, then sort. Sorting after the
        // flatten (rather than per-slice) puts every preset that matched a given descriptor
        // adjacent in the output, which is the whole point of grouping by descriptor.
        var rows = new List<(string Category, string Value, string PresetLabel, Gender Gender, int Weight)>();
        foreach (var kv in ScanResults)
        {
            if (kv.Value == null) continue;
            foreach (var d in kv.Value)
            {
                if (d == null) continue;
                rows.Add((
                    d.Category ?? "",
                    d.Value ?? "",
                    kv.Key.PresetLabel ?? "",
                    kv.Key.Gender,
                    kv.Key.Weight));
            }
        }

        rows.Sort((a, b) =>
        {
            int c = string.Compare(a.Category, b.Category, StringComparison.Ordinal);
            if (c != 0) return c;
            c = string.Compare(a.Value, b.Value, StringComparison.Ordinal);
            if (c != 0) return c;
            c = a.Gender.CompareTo(b.Gender);
            if (c != 0) return c;
            c = string.Compare(a.PresetLabel, b.PresetLabel, StringComparison.OrdinalIgnoreCase);
            if (c != 0) return c;
            return a.Weight.CompareTo(b.Weight);
        });

        foreach (var r in rows)
        {
            string[] row =
            {
                r.Category,
                r.Value,
                r.PresetLabel,
                r.Gender.ToString(),
                r.Weight.ToString(inv),
            };
            AppendRow(sb, separator, quoteCsv, row);
        }
        return rows.Count;
    }

    /// <summary>Copies the Measurements grid as TSV onto the clipboard so it pastes
    /// straight into Excel / Google Sheets without import wizards. Tab-separated avoids
    /// the comma-decimal locale headaches CSV runs into.</summary>
    private void CopyMeasurementsToClipboardTsv()
    {
        if (Measurements.Count == 0) return;
        try
        {
            var sb = new System.Text.StringBuilder();
            AppendMeasurementsTable(sb, '\t', quoteCsv: false);
            System.Windows.Clipboard.SetText(sb.ToString());
            _parent?.Logger?.LogMessage("BodyTypeProfile: copied " + Measurements.Count
                + " measurement(s) to clipboard.");
        }
        catch (Exception ex)
        {
            _parent?.Logger?.LogError("CopyMeasurementsToClipboardTsv failed: " + ex.Message);
        }
    }

    /// <summary>Builds the Name / Kind / A / B / C / D / Axis / NumeratorAxis /
    /// DenominatorAxis / LiveValue table into <paramref name="sb"/> with one row per
    /// measurement. <paramref name="separator"/> is comma for CSV or tab for TSV;
    /// <paramref name="quoteCsv"/> enables RFC 4180 quoting of fields containing the
    /// separator, a double quote, or a newline. Floats and enums format with
    /// <c>CultureInfo.InvariantCulture</c> so the CSV survives locale roundtrips.</summary>
    private void AppendMeasurementsTable(System.Text.StringBuilder sb, char separator, bool quoteCsv)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        string[] headers = { "Name", "Kind", "A", "B", "C", "D", "Axis",
                              "NumeratorAxis", "DenominatorAxis", "LiveValue" };
        AppendRow(sb, separator, quoteCsv, headers);

        foreach (var m in Measurements)
        {
            bool isRatio = m.Kind == MeasurementKind.RatioDistance;
            bool hasCD = MeasurementMath.VertexRefCount(m.Kind) == 4; // incl. TorsoTrace (sternum C, chest D)
            bool hasC = MeasurementMath.VertexRefCount(m.Kind) >= 3;
            string[] row =
            {
                m.Name ?? "",
                m.Kind.ToString(),
                // A MeasurementRatio's A / B are its numerator / denominator measurement names.
                m.Kind == MeasurementKind.MeasurementRatio ? (m.MeasurementRefA ?? "") : (m.VertexRefA ?? ""),
                m.Kind == MeasurementKind.MeasurementRatio ? (m.MeasurementRefB ?? "") : (m.VertexRefB ?? ""),
                hasC ? (m.VertexRefC ?? "") : "",
                hasCD ? (m.VertexRefD ?? "") : "",
                (m.Kind == MeasurementKind.AxisDistance
                 || m.Kind == MeasurementKind.SignedAxisDistance
                 || m.Kind == MeasurementKind.SignedPointDistance) ? m.Axis.ToString() : "",
                isRatio && m.NumeratorAxis.HasValue   ? m.NumeratorAxis.Value.ToString()   : "",
                isRatio && m.DenominatorAxis.HasValue ? m.DenominatorAxis.Value.ToString() : "",
                m.LiveValue.HasValue ? m.LiveValue.Value.ToString("F4", inv) : "",
            };
            AppendRow(sb, separator, quoteCsv, row);
        }
    }

    private static void AppendRow(System.Text.StringBuilder sb, char separator, bool quoteCsv, string[] fields)
    {
        for (int i = 0; i < fields.Length; i++)
        {
            if (i > 0) sb.Append(separator);
            sb.Append(quoteCsv ? CsvEscape(fields[i], separator) : fields[i]);
        }
        sb.Append('\n');
    }

    /// <summary>RFC 4180 quoting: wrap in double quotes when the field contains the
    /// separator, a double quote, or a line break; double internal quotes.</summary>
    private static string CsvEscape(string field, char separator)
    {
        if (string.IsNullOrEmpty(field)) return "";
        bool needsQuoting = field.IndexOf(separator) >= 0
                         || field.IndexOf('"') >= 0
                         || field.IndexOf('\n') >= 0
                         || field.IndexOf('\r') >= 0;
        if (!needsQuoting) return field;
        return "\"" + field.Replace("\"", "\"\"") + "\"";
    }

    /// <summary>Envelope classes used by the per-tab Save/Load shortcuts (Ctrl+S / Ctrl+L
    /// on the KeyVertices, Measurements, and Rules tabs). Field shape mirrors the
    /// Revised_BodyTypeProfile_Rules.json reference: a top-level array named after the
    /// collection, with documentation <c>__comment_*</c> siblings ignored by Newtonsoft
    /// on load. One class per tab so the file's top-level key documents the payload.
    /// <para>The top-level <c>IsPatch</c> flag distinguishes a wholesale snapshot (false /
    /// absent) from a partial patch (true). A patch identifies items by their natural key
    /// (Name for KeyVertices / Measurements, Id for Rules) and adds-or-replaces them in
    /// place rather than wiping the target collection. Legacy files without the flag
    /// deserialize as <c>IsPatch == false</c> (C# default), preserving the original
    /// wholesale-replace semantics. <see cref="RulesExportPayload.RulesToDelete"/> is the
    /// patch-only delete list (rule Ids); always serialized (empty by default) since this
    /// project's shared JSON settings don't ignore defaults.</para></summary>
    private class KeyVerticesExportPayload
    {
        public bool IsPatch { get; set; } = false;
        public List<NamedKeyVertex> KeyVertices { get; set; } = new();
    }
    private class MeasurementsExportPayload
    {
        public bool IsPatch { get; set; } = false;
        public List<MeasurementDefinition> Measurements { get; set; } = new();
    }
    private class RulesExportPayload
    {
        public bool IsPatch { get; set; } = false;
        public List<MeasurementRule> Rules { get; set; } = new();
        public List<string> RulesToDelete { get; set; } = new();
    }

    /// <summary>Replaces every item in <paramref name="target"/> with <paramref name="newItems"/>
    /// via per-item Remove + Add (rather than Clear()) so each existing
    /// <c>CollectionChanged</c> handler sees individual Remove/Add events for the affected
    /// rows. Clear() raises a single Reset that this codebase's per-row PropertyChanged
    /// hooks don't iterate, leaving stale subscriptions on the discarded items and stale
    /// entries in the parent's per-row caches (_kvLastNames, _measurementLastNames).
    /// O(n) and n is tiny for typical profiles, so the overhead doesn't matter.</summary>
    private static void ReplaceObservableCollection<T>(ObservableCollection<T> target, IEnumerable<T> newItems)
    {
        while (target.Count > 0) target.RemoveAt(target.Count - 1);
        foreach (var it in newItems)
        {
            if (it != null) target.Add(it);
        }
    }

    /// <summary>Writes KeyVertices to a user-chosen path as { "IsPatch": ..., "KeyVertices": [...] } JSON.
    /// Smart-mode: when 0 rows are selected or every row is selected (DataGrid SelectionMode=Extended
    /// fed by the code-behind into <see cref="_selectedKeyVertices"/>), the full collection is written
    /// with <c>IsPatch: false</c> (a full snapshot, byte-equivalent to the legacy format apart from the
    /// added flag). When a strict subset is selected, only those rows are written with <c>IsPatch: true</c>
    /// and the filename suggestion gains a <c>_patch</c> suffix — the resulting file applies as an
    /// add-or-replace-by-Name patch on load.</summary>
    private void SaveKeyVerticesToJsonFile()
    {
        if (KeyVertices.Count == 0)
        {
            MessageWindow.DisplayNotificationOK("No Key Vertices", "There are no key vertices to save.");
            return;
        }
        // Treat "0 selected" and "all selected" as wholesale export so the user doesn't
        // have to remember to clear the selection. Anything in between → patch.
        int selCount = _selectedKeyVertices.Count;
        bool isPatch = selCount > 0 && selCount < KeyVertices.Count;
        var sourceRows = isPatch ? (IEnumerable<VM_NamedKeyVertex>)_selectedKeyVertices : KeyVertices;
        string baseName = string.IsNullOrWhiteSpace(Name) ? "keyvertices" : Name.Trim().Replace(' ', '_');
        string defaultName = baseName + "_keyvertices" + (isPatch ? "_patch" : "") + ".json";
        if (!IO_Aux.SelectFileSave("", "Key Vertices JSON (*.json)|*.json|All files (*.*)|*.*",
                ".json", isPatch ? "Save Key Vertices Patch" : "Save Key Vertices", out string path, defaultName))
        {
            return;
        }
        var payload = new KeyVerticesExportPayload
        {
            IsPatch = isPatch,
            KeyVertices = sourceRows.Where(k => k != null).Select(k => k.DumpToModel()).ToList(),
        };
        JSONhandler<KeyVerticesExportPayload>.SaveJSONFile(payload, path, out bool success, out string exception);
        if (!success)
        {
            MessageWindow.DisplayNotificationOK("Save Failed", exception);
            return;
        }
        _parent?.Logger?.LogMessage("BodyTypeProfile: saved " + payload.KeyVertices.Count
            + " key vertex/vertices of profile '" + Name + "' to " + path
            + (isPatch ? " (patch)" : " (full)"));
    }

    /// <summary>Parses a Key Vertices JSON file. Branches on the top-level <c>IsPatch</c> flag:
    /// false / absent → legacy wholesale-replace with a confirmation dialog; true → add-or-replace
    /// by Name (case-sensitive, Ordinal) via <see cref="ApplyKeyVerticesPatch"/>. Legacy files
    /// without the flag deserialize as IsPatch=false (C# default) so existing JSONs still load
    /// the same way.</summary>
    private void LoadKeyVerticesFromJsonFile()
    {
        if (!IO_Aux.SelectFile("", "Key Vertices JSON (*.json)|*.json|All files (*.*)|*.*",
                "Load Key Vertices", out string path))
        {
            return;
        }
        KeyVerticesExportPayload? loaded;
        bool success;
        string exception;
        try
        {
            loaded = JSONhandler<KeyVerticesExportPayload>.LoadJSONFile(path, out success, out exception);
        }
        catch (Exception ex)
        {
            loaded = null;
            success = false;
            exception = ex.Message;
        }
        if (!success || loaded == null)
        {
            MessageWindow.DisplayNotificationOK("Load Failed",
                string.IsNullOrEmpty(exception) ? "Could not parse Key Vertices JSON." : exception);
            return;
        }
        var newItems = loaded.KeyVertices ?? new List<NamedKeyVertex>();
        if (newItems.Count == 0)
        {
            MessageWindow.DisplayNotificationOK("No Key Vertices Found",
                "The selected file contains no 'KeyVertices' array (or it is empty).");
            return;
        }
        if (loaded.IsPatch)
        {
            bool confirm = MessageWindow.DisplayNotificationYesNo("Apply Key Vertices Patch?",
                "This patch will add or replace " + newItems.Count + " key vertex/vertices by Name "
                + "(existing rows with the same Name are updated in place; new names are appended).\n\nContinue?");
            if (!confirm) return;
            int beforeCount = KeyVertices.Count;
            ApplyKeyVerticesPatch(newItems);
            _parent?.Logger?.LogMessage("BodyTypeProfile: patched profile '" + Name + "' with "
                + newItems.Count + " key-vertex add/edit entries from " + path
                + " (" + beforeCount + " → " + KeyVertices.Count + ")");
            return;
        }
        if (KeyVertices.Count > 0)
        {
            bool confirm = MessageWindow.DisplayNotificationYesNo("Replace Key Vertices?",
                "This will replace the current " + KeyVertices.Count + " key vertex/vertices with "
                + newItems.Count + " loaded entries.\n\nContinue?");
            if (!confirm) return;
        }
        ReplaceObservableCollection(KeyVertices, newItems.Where(k => k != null).Select(k => new VM_NamedKeyVertex(k, this)));
        _parent?.Logger?.LogMessage("BodyTypeProfile: loaded " + KeyVertices.Count
            + " key vertex/vertices into profile '" + Name + "' from " + path);
    }

    /// <summary>Applies a KeyVertices patch in place: each incoming model adds-or-replaces by
    /// <see cref="NamedKeyVertex.Name"/> (Ordinal, trimmed). Replacement preserves the row's
    /// original index (Remove + Insert at the same slot) so the user perceives an "edit in place".
    /// Never calls <c>Clear()</c>; uses the same per-item Remove/Add discipline as
    /// <see cref="ReplaceObservableCollection{T}"/> so per-row CollectionChanged subscriptions
    /// stay correct. After the pass runs <see cref="RecomputeDuplicateKeyVertexNames"/> once for
    /// a clean aggregate state.</summary>
    private void ApplyKeyVerticesPatch(List<NamedKeyVertex> incoming)
    {
        if (incoming == null) return;
        // First-row-wins on duplicate names within KeyVertices — matches RecomputeDuplicateKeyVertexNames.
        var byName = new Dictionary<string, VM_NamedKeyVertex>(StringComparer.Ordinal);
        foreach (var vm in KeyVertices)
        {
            if (vm == null) continue;
            var n = vm.Name?.Trim() ?? "";
            if (n.Length == 0) continue;
            if (!byName.ContainsKey(n)) byName[n] = vm;
        }
        foreach (var model in incoming)
        {
            if (model == null) continue;
            var n = model.Name?.Trim() ?? "";
            if (n.Length == 0) continue;
            if (byName.TryGetValue(n, out var existing))
            {
                int idx = KeyVertices.IndexOf(existing);
                if (idx < 0)
                {
                    // Drifted dict (shouldn't happen, but be defensive).
                    KeyVertices.Add(new VM_NamedKeyVertex(model, this));
                    continue;
                }
                KeyVertices.RemoveAt(idx);
                var replacement = new VM_NamedKeyVertex(model, this);
                KeyVertices.Insert(idx, replacement);
                byName[n] = replacement;
            }
            else
            {
                var added = new VM_NamedKeyVertex(model, this);
                KeyVertices.Add(added);
                byName[n] = added;
            }
        }
        RecomputeDuplicateKeyVertexNames();
    }

    /// <summary>Writes the current Measurements to a user-chosen path as
    /// { "IsPatch": false, "Measurements": [...] } JSON. The LiveValue column is not persisted —
    /// it's a runtime readout, not a field of <see cref="MeasurementDefinition"/>.</summary>
    private void SaveMeasurementsToJsonFile()
    {
        if (Measurements.Count == 0)
        {
            MessageWindow.DisplayNotificationOK("No Measurements", "There are no measurements to save.");
            return;
        }
        string baseName = string.IsNullOrWhiteSpace(Name) ? "measurements" : Name.Trim().Replace(' ', '_');
        if (!IO_Aux.SelectFileSave("", "Measurements JSON (*.json)|*.json|All files (*.*)|*.*",
                ".json", "Save Measurements", out string path, baseName + "_measurements.json"))
        {
            return;
        }
        var payload = new MeasurementsExportPayload
        {
            IsPatch = false,
            Measurements = Measurements.Select(m => m.DumpToModel()).ToList(),
        };
        JSONhandler<MeasurementsExportPayload>.SaveJSONFile(payload, path, out bool success, out string exception);
        if (!success)
        {
            MessageWindow.DisplayNotificationOK("Save Failed", exception);
            return;
        }
        _parent?.Logger?.LogMessage("BodyTypeProfile: saved " + Measurements.Count
            + " measurement(s) of profile '" + Name + "' to " + path);
    }

    /// <summary>Patch-export the rows currently selected in the Measurements DataGrid (fed by the
    /// code-behind into <see cref="_selectedMeasurements"/>) as { "IsPatch": true,
    /// "Measurements": [...] } JSON. No selection → user-facing OK and bail; we never silently
    /// fall through to a full export because Ctrl+S is already the full-export shortcut and a
    /// "patch with everything" file would be confusing.</summary>
    private void SaveMeasurementsPatchToJsonFile()
    {
        if (_selectedMeasurements.Count == 0)
        {
            MessageWindow.DisplayNotificationOK("No Selection",
                "Select one or more measurement rows in the grid first, then re-trigger the patch export.");
            return;
        }
        string baseName = string.IsNullOrWhiteSpace(Name) ? "measurements" : Name.Trim().Replace(' ', '_');
        if (!IO_Aux.SelectFileSave("", "Measurements JSON (*.json)|*.json|All files (*.*)|*.*",
                ".json", "Save Measurements Patch", out string path, baseName + "_measurements_patch.json"))
        {
            return;
        }
        var payload = new MeasurementsExportPayload
        {
            IsPatch = true,
            Measurements = _selectedMeasurements.Where(m => m != null).Select(m => m.DumpToModel()).ToList(),
        };
        JSONhandler<MeasurementsExportPayload>.SaveJSONFile(payload, path, out bool success, out string exception);
        if (!success)
        {
            MessageWindow.DisplayNotificationOK("Save Failed", exception);
            return;
        }
        _parent?.Logger?.LogMessage("BodyTypeProfile: saved " + payload.Measurements.Count
            + " measurement(s) of profile '" + Name + "' to " + path + " (patch)");
    }

    /// <summary>Parses a Measurements JSON file. Branches on the top-level <c>IsPatch</c> flag:
    /// false / absent → legacy wholesale-replace with a confirmation dialog; true → add-or-replace
    /// by Name via <see cref="ApplyMeasurementsPatch"/>.</summary>
    private void LoadMeasurementsFromJsonFile()
    {
        if (!IO_Aux.SelectFile("", "Measurements JSON (*.json)|*.json|All files (*.*)|*.*",
                "Load Measurements", out string path))
        {
            return;
        }
        MeasurementsExportPayload? loaded;
        bool success;
        string exception;
        try
        {
            loaded = JSONhandler<MeasurementsExportPayload>.LoadJSONFile(path, out success, out exception);
        }
        catch (Exception ex)
        {
            loaded = null;
            success = false;
            exception = ex.Message;
        }
        if (!success || loaded == null)
        {
            MessageWindow.DisplayNotificationOK("Load Failed",
                string.IsNullOrEmpty(exception) ? "Could not parse Measurements JSON." : exception);
            return;
        }
        var newItems = loaded.Measurements ?? new List<MeasurementDefinition>();
        if (newItems.Count == 0)
        {
            MessageWindow.DisplayNotificationOK("No Measurements Found",
                "The selected file contains no 'Measurements' array (or it is empty).");
            return;
        }
        if (loaded.IsPatch)
        {
            bool confirm = MessageWindow.DisplayNotificationYesNo("Apply Measurements Patch?",
                "This patch will add or replace " + newItems.Count + " measurement(s) by Name "
                + "(existing rows with the same Name are updated in place; new names are appended).\n\nContinue?");
            if (!confirm) return;
            int beforeCount = Measurements.Count;
            ApplyMeasurementsPatch(newItems);
            _parent?.Logger?.LogMessage("BodyTypeProfile: patched profile '" + Name + "' with "
                + newItems.Count + " measurement add/edit entries from " + path
                + " (" + beforeCount + " → " + Measurements.Count + ")");
            return;
        }
        if (Measurements.Count > 0)
        {
            bool confirm = MessageWindow.DisplayNotificationYesNo("Replace Measurements?",
                "This will replace the current " + Measurements.Count + " measurement(s) with "
                + newItems.Count + " loaded measurement(s).\n\nContinue?");
            if (!confirm) return;
        }
        ReplaceObservableCollection(Measurements, newItems.Where(m => m != null).Select(m => new VM_MeasurementDefinition(m, this)));
        _parent?.Logger?.LogMessage("BodyTypeProfile: loaded " + Measurements.Count
            + " measurement(s) into profile '" + Name + "' from " + path);
    }

    /// <summary>Applies a Measurements patch in place: each incoming model adds-or-replaces by
    /// <see cref="MeasurementDefinition.Name"/> (Ordinal, trimmed), preserving the original row
    /// index on replacement. Runs <see cref="RecomputeDuplicateMeasurementNames"/> and
    /// <see cref="RecomputeMeasurementRefValidity"/> once at the end so aggregate validation
    /// reflects the final state rather than transient in-flight Remove+Insert pairs.</summary>
    private void ApplyMeasurementsPatch(List<MeasurementDefinition> incoming)
    {
        if (incoming == null) return;
        var byName = new Dictionary<string, VM_MeasurementDefinition>(StringComparer.Ordinal);
        foreach (var vm in Measurements)
        {
            if (vm == null) continue;
            var n = vm.Name?.Trim() ?? "";
            if (n.Length == 0) continue;
            if (!byName.ContainsKey(n)) byName[n] = vm;
        }
        foreach (var model in incoming)
        {
            if (model == null) continue;
            var n = model.Name?.Trim() ?? "";
            if (n.Length == 0) continue;
            if (byName.TryGetValue(n, out var existing))
            {
                int idx = Measurements.IndexOf(existing);
                if (idx < 0)
                {
                    Measurements.Add(new VM_MeasurementDefinition(model, this));
                    continue;
                }
                Measurements.RemoveAt(idx);
                var replacement = new VM_MeasurementDefinition(model, this);
                Measurements.Insert(idx, replacement);
                byName[n] = replacement;
            }
            else
            {
                var added = new VM_MeasurementDefinition(model, this);
                Measurements.Add(added);
                byName[n] = added;
            }
        }
        RecomputeDuplicateMeasurementNames();
        RecomputeMeasurementRefValidity();
    }

    /// <summary>Writes the current Rules collection to a user-chosen path as
    /// { "IsPatch": false, "Rules": [...], "RulesToDelete": [] } JSON. Default filename derives
    /// from the profile name.</summary>
    private void SaveRulesToJsonFile()
    {
        if (Rules.Count == 0)
        {
            MessageWindow.DisplayNotificationOK("No Rules", "There are no rules to save.");
            return;
        }
        string baseName = string.IsNullOrWhiteSpace(Name) ? "rules" : Name.Trim().Replace(' ', '_');
        string defaultName = baseName + "_rules.json";
        if (!IO_Aux.SelectFileSave("", "Rules JSON (*.json)|*.json|All files (*.*)|*.*",
                ".json", "Save Rules", out string path, defaultName))
        {
            return;
        }
        var payload = new RulesExportPayload
        {
            IsPatch = false,
            Rules = Rules.Select(r => r.DumpToModel()).ToList(),
            RulesToDelete = new List<string>(),
        };
        JSONhandler<RulesExportPayload>.SaveJSONFile(payload, path, out bool success, out string exception);
        if (!success)
        {
            MessageWindow.DisplayNotificationOK("Save Failed", exception);
            return;
        }
        _parent?.Logger?.LogMessage("BodyTypeProfile: saved " + Rules.Count
            + " rule(s) of profile '" + Name + "' to " + path);
    }

    /// <summary>Returns the rules that fall under the current <see cref="SelectedRuleTreeNode"/>:
    /// every rule for a Category node, the exact (Category, Value) match for a Value node, empty
    /// for null. Predicate matches <see cref="RefreshFilteredRules"/> exactly so the patch export
    /// and the right-pane filter stay in sync (FilteredRules itself is a view-side rebuild target
    /// and could be stale by the time the command fires; recomputing avoids that hazard).</summary>
    private List<VM_MeasurementRule> GetRulesUnderSelectedTreeNode()
    {
        var result = new List<VM_MeasurementRule>();
        switch (SelectedRuleTreeNode)
        {
            case VM_RuleTreeValueNode v:
                foreach (var r in Rules)
                {
                    if (r == null) continue;
                    if (string.Equals(r.DescriptorCategory, v.Category, StringComparison.Ordinal)
                        && string.Equals(r.DescriptorValue, v.Value, StringComparison.Ordinal))
                    {
                        result.Add(r);
                    }
                }
                break;
            case VM_RuleTreeCategoryNode c:
                foreach (var r in Rules)
                {
                    if (r == null) continue;
                    if (string.Equals(r.DescriptorCategory, c.Category, StringComparison.Ordinal))
                    {
                        result.Add(r);
                    }
                }
                break;
        }
        return result;
    }

    /// <summary>Ctrl+Shift+P on the Rules tab: writes the rules under the currently-selected
    /// TreeView node as { "IsPatch": true, "Rules": [...], "RulesToDelete": [] }. No node
    /// selected, or selected node has no rules → user-facing OK and bail.</summary>
    private void SaveRulesPatchToJsonFile()
    {
        var picked = GetRulesUnderSelectedTreeNode();
        if (picked.Count == 0)
        {
            MessageWindow.DisplayNotificationOK("No Rules Selected",
                "Select a Category or Value node in the Rules tree first. The patch will include "
                + "every rule under that node.");
            return;
        }
        string baseName = string.IsNullOrWhiteSpace(Name) ? "rules" : Name.Trim().Replace(' ', '_');
        if (!IO_Aux.SelectFileSave("", "Rules JSON (*.json)|*.json|All files (*.*)|*.*",
                ".json", "Save Rules Patch", out string path, baseName + "_rules_patch.json"))
        {
            return;
        }
        var payload = new RulesExportPayload
        {
            IsPatch = true,
            Rules = picked.Select(r => r.DumpToModel()).ToList(),
            RulesToDelete = new List<string>(),
        };
        JSONhandler<RulesExportPayload>.SaveJSONFile(payload, path, out bool success, out string exception);
        if (!success)
        {
            MessageWindow.DisplayNotificationOK("Save Failed", exception);
            return;
        }
        _parent?.Logger?.LogMessage("BodyTypeProfile: saved " + payload.Rules.Count
            + " rule(s) of profile '" + Name + "' to " + path + " (patch)");
    }

    /// <summary>Ctrl+Shift+Alt+P on the Rules tab: opens the rule-delete picker window,
    /// pre-seeded with the rules under the currently-selected tree node as the add/edit set.
    /// On OK, writes { "IsPatch": true, "Rules": [...], "RulesToDelete": [...] } with both
    /// the (possibly refined) add/edit list and the user-marked deletion Ids.</summary>
    private void SaveRulesPatchWithDeletesToJsonFile()
    {
        var addEditSeed = GetRulesUnderSelectedTreeNode();
        var picker = new VM_RuleDeleteExportPicker(Rules, addEditSeed);
        var win = new Window_RuleDeleteExportPicker
        {
            DataContext = picker,
            Owner = System.Windows.Application.Current?.MainWindow,
        };
        win.ShowDialog();
        if (!picker.Confirmed)
        {
            return;
        }
        var addEditModels = picker.AddEditModels;
        var deleteIds = picker.DeleteIds;
        if (addEditModels.Count == 0 && deleteIds.Count == 0)
        {
            MessageWindow.DisplayNotificationOK("Empty Patch",
                "The picker produced no add/edit entries and no deletions — nothing to write.");
            return;
        }
        string baseName = string.IsNullOrWhiteSpace(Name) ? "rules" : Name.Trim().Replace(' ', '_');
        if (!IO_Aux.SelectFileSave("", "Rules JSON (*.json)|*.json|All files (*.*)|*.*",
                ".json", "Save Rules Patch (with deletes)", out string path, baseName + "_rules_patch.json"))
        {
            return;
        }
        var payload = new RulesExportPayload
        {
            IsPatch = true,
            Rules = addEditModels.ToList(),
            RulesToDelete = deleteIds.ToList(),
        };
        JSONhandler<RulesExportPayload>.SaveJSONFile(payload, path, out bool success, out string exception);
        if (!success)
        {
            MessageWindow.DisplayNotificationOK("Save Failed", exception);
            return;
        }
        _parent?.Logger?.LogMessage("BodyTypeProfile: saved " + payload.Rules.Count
            + " rule add/edit + " + payload.RulesToDelete.Count
            + " rule delete(s) of profile '" + Name + "' to " + path + " (patch)");
    }

    /// <summary>Parses a Rules JSON file at a user-chosen path. Branches on the top-level
    /// <c>IsPatch</c> flag: false / absent → legacy wholesale-replace with a confirmation
    /// dialog; true → delete-then-add/replace by Id via <see cref="ApplyRulesPatch"/>.
    /// Tolerates the documentation comment fields in the reference format (they deserialize
    /// as unknown properties Newtonsoft ignores).</summary>
    private void LoadRulesFromJsonFile()
    {
        if (!IO_Aux.SelectFile("", "Rules JSON (*.json)|*.json|All files (*.*)|*.*",
                "Load Rules", out string path))
        {
            return;
        }
        RulesExportPayload? loaded;
        bool success;
        string exception;
        try
        {
            loaded = JSONhandler<RulesExportPayload>.LoadJSONFile(path, out success, out exception);
        }
        catch (Exception ex)
        {
            loaded = null;
            success = false;
            exception = ex.Message;
        }
        if (!success || loaded == null)
        {
            MessageWindow.DisplayNotificationOK("Load Failed",
                string.IsNullOrEmpty(exception) ? "Could not parse Rules JSON." : exception);
            return;
        }
        var newRules = loaded.Rules ?? new List<MeasurementRule>();
        var deleteIds = loaded.RulesToDelete ?? new List<string>();
        if (loaded.IsPatch)
        {
            int addEditCount = newRules.Count(r => r != null);
            int deleteCount = deleteIds.Count(s => !string.IsNullOrWhiteSpace(s));
            if (addEditCount == 0 && deleteCount == 0)
            {
                MessageWindow.DisplayNotificationOK("Patch is Empty",
                    "The selected patch contains no rules to add/edit and no rules to delete.");
                return;
            }
            // Defensive: a hand-edited file may omit Id or leave nested collections null.
            // Fix in place before the VM ctor sees them, rather than crashing it.
            foreach (var r in newRules)
            {
                if (r == null) continue;
                if (string.IsNullOrEmpty(r.Id)) r.Id = Guid.NewGuid().ToString("N");
                if (r.Descriptor == null) r.Descriptor = new BodyShapeDescriptor.LabelSignature();
                if (r.GroupsORlogic == null) r.GroupsORlogic = new List<AndGatedMeasurementGroup>();
            }
            bool confirm = MessageWindow.DisplayNotificationYesNo("Apply Rules Patch?",
                "This patch will:\n\n"
                + "  • Add or replace " + addEditCount + " rule(s) by Id\n"
                + "  • Delete " + deleteCount + " rule(s) by Id\n\n"
                + "(Existing rules with the same Id are updated in place. Unknown Ids in the delete "
                + "list are skipped.)\n\nContinue?");
            if (!confirm) return;
            int beforeCount = Rules.Count;
            ApplyRulesPatch(newRules, deleteIds);
            _parent?.Logger?.LogMessage("BodyTypeProfile: patched profile '" + Name + "' with "
                + addEditCount + " rule add/edit + " + deleteCount + " rule delete(s) from " + path
                + " (" + beforeCount + " → " + Rules.Count + ")");
            return;
        }
        if (newRules.Count == 0)
        {
            MessageWindow.DisplayNotificationOK("No Rules Found",
                "The selected file contains no 'Rules' array (or it is empty).");
            return;
        }
        if (Rules.Count > 0)
        {
            bool confirm = MessageWindow.DisplayNotificationYesNo("Replace Rules?",
                "This will replace the current " + Rules.Count + " rule(s) with "
                + newRules.Count + " loaded rule(s).\n\nContinue?");
            if (!confirm) return;
        }
        // Defensive: a hand-edited file may omit Id or leave nested collections null.
        // Fix in place before the VM ctor sees them, rather than crashing it.
        foreach (var r in newRules)
        {
            if (r == null) continue;
            if (string.IsNullOrEmpty(r.Id)) r.Id = Guid.NewGuid().ToString("N");
            if (r.Descriptor == null) r.Descriptor = new BodyShapeDescriptor.LabelSignature();
            if (r.GroupsORlogic == null) r.GroupsORlogic = new List<AndGatedMeasurementGroup>();
        }
        ReplaceObservableCollection(Rules, newRules.Where(r => r != null).Select(r => new VM_MeasurementRule(r, this)));
        _parent?.Logger?.LogMessage("BodyTypeProfile: loaded " + Rules.Count
            + " rule(s) into profile '" + Name + "' from " + path);
    }

    /// <summary>Applies a Rules patch in place: deletes first (skipping any Id that's also in
    /// the add/edit set so the add wins), then adds-or-replaces by Id. Replacement preserves the
    /// row's original index. Calls <see cref="RebuildRuleTree"/> + <see cref="RefreshFilteredRules"/>
    /// once at the end (batch path) rather than per mutation so the tree doesn't churn N times.</summary>
    private void ApplyRulesPatch(List<MeasurementRule> incoming, List<string> deleteIds)
    {
        if (incoming == null) incoming = new List<MeasurementRule>();
        if (deleteIds == null) deleteIds = new List<string>();
        var incomingIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in incoming)
        {
            if (r == null) continue;
            if (!string.IsNullOrWhiteSpace(r.Id)) incomingIds.Add(r.Id);
        }
        var byId = new Dictionary<string, VM_MeasurementRule>(StringComparer.Ordinal);
        foreach (var vm in Rules)
        {
            if (vm == null) continue;
            if (string.IsNullOrEmpty(vm.Id)) continue;
            if (!byId.ContainsKey(vm.Id)) byId[vm.Id] = vm;
        }
        // Delete first: drop rules whose Id appears in deleteIds AND not in incomingIds (a
        // patch that both re-asserts and deletes the same Id resolves to "keep the add/edit").
        int actuallyDeleted = 0, skippedUnknown = 0, skippedOverridden = 0;
        foreach (var rawId in deleteIds)
        {
            if (string.IsNullOrWhiteSpace(rawId)) continue;
            if (incomingIds.Contains(rawId)) { skippedOverridden++; continue; }
            if (!byId.TryGetValue(rawId, out var target)) { skippedUnknown++; continue; }
            Rules.Remove(target);
            byId.Remove(rawId);
            actuallyDeleted++;
        }
        if (skippedUnknown > 0 || skippedOverridden > 0)
        {
            _parent?.Logger?.LogMessage("BodyTypeProfile: rules-patch delete-list skips: "
                + skippedUnknown + " unknown Id(s), " + skippedOverridden
                + " Id(s) also present in the add/edit set");
        }
        // Then add-or-replace.
        foreach (var model in incoming)
        {
            if (model == null) continue;
            var id = model.Id;
            if (!string.IsNullOrEmpty(id) && byId.TryGetValue(id, out var existing))
            {
                int idx = Rules.IndexOf(existing);
                if (idx < 0)
                {
                    Rules.Add(new VM_MeasurementRule(model, this));
                    continue;
                }
                Rules.RemoveAt(idx);
                var replacement = new VM_MeasurementRule(model, this);
                Rules.Insert(idx, replacement);
                byId[id] = replacement;
            }
            else
            {
                var added = new VM_MeasurementRule(model, this);
                Rules.Add(added);
                if (!string.IsNullOrEmpty(id)) byId[id] = added;
            }
        }
        RebuildRuleTree();
        RefreshFilteredRules();
    }

    private static string NextDefaultName(string prefix, IEnumerable<string> existing)
    {
        var taken = new HashSet<string>(existing.Where(s => !string.IsNullOrEmpty(s)));
        for (int i = 1; i < 1000; i++)
        {
            var candidate = prefix + "_" + i;
            if (!taken.Contains(candidate)) return candidate;
        }
        return prefix + "_" + Guid.NewGuid().ToString("N").Substring(0, 6);
    }

    /// <summary>Returns the first <c>{typed}_N</c> (N starting at 2) that doesn't collide
    /// with any name in <paramref name="taken"/>, comparing case-sensitively to match the
    /// downstream lookup dictionaries. Used by the edit-time collision dialog's "Rename"
    /// branch — distinct from <see cref="NextDefaultName"/> which generates fresh sequential
    /// names from a bare prefix. Starts at 2 because the typed name itself is the implied
    /// "_1"; the suffix gives the user's intended name a numeric sibling rather than
    /// shifting them into a generic prefix sequence.</summary>
    public static string GenerateUniqueNameFrom(string typed, IEnumerable<string> taken)
    {
        var typedTrimmed = (typed ?? "").Trim();
        if (string.IsNullOrEmpty(typedTrimmed)) typedTrimmed = "Name";
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (taken != null)
        {
            foreach (var t in taken)
            {
                if (!string.IsNullOrEmpty(t)) set.Add(t.Trim());
            }
        }
        for (int i = 2; i < 1000; i++)
        {
            var candidate = typedTrimmed + "_" + i;
            if (!set.Contains(candidate)) return candidate;
        }
        return typedTrimmed + "_" + Guid.NewGuid().ToString("N").Substring(0, 6);
    }

    public BodyTypeProfile DumpToModel()
    {
        var model = new BodyTypeProfile
        {
            Id = Id,
            Name = Name?.Trim() ?? "",
            BodyTypeName = BodyTypeName?.Trim() ?? "",
            Fingerprint = new TopologyFingerprint
            {
                VertexCount = FingerprintVertexCount,
                ShapeVertexCounts = ParseShapeCounts(FingerprintShapeCounts),
                SampleIndices = _source.Fingerprint?.SampleIndices ?? new List<int>(),
            },
            BaseMeshAnchors = BaseMeshAnchors.ToList(),
            KeyVertices = KeyVertices.Select(k => k.DumpToModel()).ToList(),
            Regions = Regions.Select(r => r.DumpToModel()).ToList(),
            Measurements = Measurements.Select(m => m.DumpToModel()).ToList(),
            Rules = Rules.Select(r => r.DumpToModel()).ToList(),
            DefaultDescriptorValuesByCategory = new Dictionary<string, string>(_defaultValueByCategory, StringComparer.Ordinal),
            PresetAnnotations = PresetAnnotations.Select(CloneAnnotation).ToList(),
            AnnotatorPrefs = CloneAnnotatorPrefs(AnnotatorPrefs),
        };
        return model;
    }

    private static PresetAnnotation CloneAnnotation(PresetAnnotation src)
    {
        if (src == null) return null;
        var copy = new PresetAnnotation
        {
            PresetLabel = src.PresetLabel ?? "",
            PresetGender = src.PresetGender,
            Weight = src.Weight,
        };
        if (src.Descriptors != null)
        {
            foreach (var d in src.Descriptors)
            {
                if (d == null) continue;
                copy.Descriptors.Add(new BodyShapeDescriptor.LabelSignature { Category = d.Category, Value = d.Value });
            }
        }
        // Alias siblings are part of the annotation's meaning, not decoration: DumpToModel is the
        // save path, so dropping them here would silently discard the de-duplication information
        // the annotation queue recorded, every time the settings are written.
        if (src.AliasLabels != null)
        {
            copy.AliasLabels = new List<string>(src.AliasLabels);
        }
        return copy;
    }

    private static AnnotatorPreferences CloneAnnotatorPrefs(AnnotatorPreferences src)
    {
        var copy = new AnnotatorPreferences();
        if (src == null) return copy;
        copy.SelectionAlgorithm = src.SelectionAlgorithm;
        copy.SynthesisAlgorithm = src.SynthesisAlgorithm;
        if (src.WeightSlots != null) copy.WeightSlots = new List<int>(src.WeightSlots);
        if (src.VisibleMeasurementColumns != null) copy.VisibleMeasurementColumns = new List<string>(src.VisibleMeasurementColumns);
        // Annotation-queue settings. Same reasoning as the lists above -- this clone feeds
        // DumpToModel, so anything not copied here is reset on every save.
        copy.QueueTargetCategory = src.QueueTargetCategory ?? "";
        copy.QueuePolicy = src.QueuePolicy;
        copy.QueueSpreadMeasurement = src.QueueSpreadMeasurement ?? "";
        copy.QueueBinCount = src.QueueBinCount;
        copy.QueueRandomFraction = src.QueueRandomFraction;
        copy.QueueSeed = src.QueueSeed;
        copy.QueueIncludeAnnotated = src.QueueIncludeAnnotated;
        copy.QueueDedupeAliases = src.QueueDedupeAliases;
        copy.QueueWeightCoherent = src.QueueWeightCoherent;
        copy.QueuePrefetch = src.QueuePrefetch;
        copy.QueueCaseListPath = src.QueueCaseListPath ?? "";
        return copy;
    }

    private static Dictionary<string, int> ParseShapeCounts(string csv)
    {
        var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(csv)) return result;
        foreach (var token in csv.Split(','))
        {
            var parts = token.Split(':');
            if (parts.Length != 2) continue;
            var name = parts[0].Trim();
            if (string.IsNullOrEmpty(name)) continue;
            if (int.TryParse(parts[1].Trim(), out int count))
            {
                result[name] = count;
            }
        }
        return result;
    }

    // --- Match Presets scan cache (Phase 5 authoring-time feature) ---

    /// <summary>Per-(preset, weight) matched descriptors from the last scan, keyed by
    /// (PresetLabel, Gender, Weight). The descriptor lists include both draft and promoted
    /// matches — the whole point of the scan is to preview what draft rules would do. Cleared
    /// and repopulated by <see cref="VM_BodyTypeProfileEditor.RunScanAsync"/>.</summary>
    public Dictionary<(string PresetLabel, Gender Gender, int Weight), List<BodyShapeDescriptor.LabelSignature>> ScanResults { get; } = new();

    /// <summary>Per-(preset, weight) external seeds -- the stored Manual annotations -- captured alongside <see cref="ScanResults"/> by
    /// <see cref="RebuildScanResultsFromCache"/>. <see cref="ScanResults"/> holds the classifier's
    /// output only, and seeds are never emitted there (they gate DescriptorRef conditions and
    /// suppress their Category's default); so a slider-only Category (e.g. BellyMorph) would show
    /// nothing but its default. The Match Presets list merges these back in for filtering and
    /// display (<see cref="VM_BodyTypeProfileEditor.RefreshMatchingPresets"/>); other consumers
    /// keep reading the pure classifier output.</summary>
    public Dictionary<(string PresetLabel, Gender Gender, int Weight), HashSet<(string Category, string Value)>> SeedDescriptors { get; } = new();

    /// <summary><see cref="ScanResults"/>[<paramref name="key"/>] plus that key's
    /// <see cref="SeedDescriptors"/>, de-duplicated: every descriptor the preset carries at that
    /// weight, whichever source produced it.</summary>
    internal IReadOnlyList<BodyShapeDescriptor.LabelSignature> GetMatchesWithSeeds(
        (string PresetLabel, Gender Gender, int Weight) key,
        List<BodyShapeDescriptor.LabelSignature> classifierMatches)
    {
        if (!SeedDescriptors.TryGetValue(key, out var seeds) || seeds.Count == 0) return classifierMatches;
        var merged = new List<BodyShapeDescriptor.LabelSignature>(classifierMatches);
        var have = classifierMatches.Select(m => (m.Category, m.Value)).ToHashSet();
        foreach (var s in seeds)
            if (have.Add(s)) merged.Add(new BodyShapeDescriptor.LabelSignature { Category = s.Category, Value = s.Value });
        return merged;
    }

    /// <summary>True when the cache is empty or out of date (rules/measurements/key vertices
    /// changed after the last scan). Surfaces in the UI as a "Results stale — re-scan" nudge.</summary>
    public bool ScanResultsStale { get; set; } = true;

    /// <summary>PropertyChanged forwarder for leaf VM edits (measurement row fields, rule
    /// descriptor fields, condition threshold values) that should invalidate the scan cache.</summary>
    private void OnScanInvalidatingChange(object? sender, PropertyChangedEventArgs e)
    {
        // Skip condition properties that are pure UI state and don't change what the rule tests:
        //  - ValueText: a string proxy for Value; the real Value change already invalidates, and
        //    skipping it keeps half-typed input like "1." from flagging results stale early.
        //  - ConditionReadout / ConditionConforms: the live per-condition badge, rewritten on every
        //    preview load. Letting these invalidate would mark the scan stale (and blank + rebuild
        //    the Rules-tab list, losing scroll/selection) every time the user previews a preset.
        if (sender is VM_MeasurementCondition
            && (e.PropertyName == nameof(VM_MeasurementCondition.ValueText)
                || e.PropertyName == nameof(VM_MeasurementCondition.ConditionReadout)
                || e.PropertyName == nameof(VM_MeasurementCondition.ConditionConforms)
                || e.PropertyName == nameof(VM_MeasurementCondition.IsMeasurementRefDisabled)))
        {
            return;
        }
        // Descriptions are documentation only; typing in one must not mark results stale or rebuild
        // the Rules-tab list under the caret.
        if ((sender is VM_MeasurementRule && e.PropertyName == nameof(VM_MeasurementRule.Description))
            || (sender is VM_AndGatedMeasurementGroup && e.PropertyName == nameof(VM_AndGatedMeasurementGroup.Description)))
        {
            return;
        }

        // Re-derive staleness (no-ops on an edit-then-revert) instead of latching it true. Only the
        // rule layer is inspected — a rule edit never re-checks measurements or key vertices.
        RevalidateRulesStale();
        // Piggyback ref-validity recompute on the existing per-condition subscription. The
        // sender's MeasurementName change is the only condition-side edit that affects
        // validity; gating on the property name keeps the per-keystroke threshold/value
        // edits from re-walking the rule tree. IsMeasurementRefValid is written by the
        // recompute itself — skip to avoid recursion.
        if (sender is VM_MeasurementCondition
            && e.PropertyName != nameof(VM_MeasurementCondition.IsMeasurementRefValid)
            && (e.PropertyName == nameof(VM_MeasurementCondition.MeasurementName)
                || e.PropertyName == nameof(VM_MeasurementCondition.Kind)
                || string.IsNullOrEmpty(e.PropertyName)))
        {
            RecomputeConditionRefValidity();
        }
    }

    /// <summary>Marks the scan cache stale and tells the parent editor to refresh the
    /// Match Presets list so the stale badge appears immediately.</summary>
    private void MarkScanResultsStale()
    {
        ScanResultsStale = true;
        _parent?.OnProfileScanStale(this);
    }

    private void HookRuleForScanInvalidation(VM_MeasurementRule r)
    {
        if (r == null) return;
        r.PropertyChanged += OnScanInvalidatingChange;
        foreach (var g in r.Groups) HookGroupForScanInvalidation(g);
        r.Groups.CollectionChanged += (_, args) =>
        {
            if (args.OldItems != null)
                foreach (VM_AndGatedMeasurementGroup g in args.OldItems) UnhookGroupForScanInvalidation(g);
            if (args.NewItems != null)
                foreach (VM_AndGatedMeasurementGroup g in args.NewItems) HookGroupForScanInvalidation(g);
            RevalidateRulesStale();
        };
    }

    private void UnhookRuleForScanInvalidation(VM_MeasurementRule r)
    {
        if (r == null) return;
        r.PropertyChanged -= OnScanInvalidatingChange;
        foreach (var g in r.Groups) UnhookGroupForScanInvalidation(g);
    }

    private void HookGroupForScanInvalidation(VM_AndGatedMeasurementGroup g)
    {
        if (g == null) return;
        // Group-level PropertyChanged catches IsDisabled toggles (per-branch mute). Without
        // this hook, ticking the Disable checkbox would mute the branch silently — the
        // descriptor list wouldn't re-derive until the next manual scan because no
        // cache-invalidating event would fire.
        g.PropertyChanged += OnScanInvalidatingChange;
        foreach (var c in g.Conditions) c.PropertyChanged += OnScanInvalidatingChange;
        g.Conditions.CollectionChanged += (_, args) =>
        {
            if (args.OldItems != null)
                foreach (VM_MeasurementCondition c in args.OldItems) c.PropertyChanged -= OnScanInvalidatingChange;
            if (args.NewItems != null)
                foreach (VM_MeasurementCondition c in args.NewItems) c.PropertyChanged += OnScanInvalidatingChange;
            RevalidateRulesStale();
        };
    }

    private void UnhookGroupForScanInvalidation(VM_AndGatedMeasurementGroup g)
    {
        if (g == null) return;
        g.PropertyChanged -= OnScanInvalidatingChange;
        foreach (var c in g.Conditions) c.PropertyChanged -= OnScanInvalidatingChange;
    }

    // --- Shared measurements cache (Match Presets ↔ Label-Then-Suggest) ---

    /// <summary>Per-iteration output of a Match Presets / Label-Then-Suggest scan, keyed by
    /// (preset, gender, weight). Both scans write here on a cache miss and read here on a
    /// cache hit, so scanning from one tab pre-populates the other. Survives rule edits —
    /// only changes that affect the underlying numbers (KeyVertices, MeasurementDefinitions)
    /// invalidate it via <see cref="MarkMeasurementCacheStale"/>.</summary>
    public Dictionary<(string PresetLabel, Gender Gender, int Weight), MeasurementCacheEntry> MeasurementCache { get; } = new();

    /// <summary>(Label, gender) of presets hidden AND disabled in the BodySlides menu; empty without an editor parent.</summary>
    internal HashSet<(string Label, Gender Gender)> GetExcludedPresetKeys()
        => _parent?.GetExcludedPresetKeys() ?? new HashSet<(string, Gender)>();

    /// <summary><see cref="MeasurementCache"/> minus the slices of hidden-and-disabled presets: the view
    /// every preset-listing consumer (Rules-tab matches, Show Spread, histogram, annotation table) reads.
    /// The cache itself keeps those slices so un-hiding a preset needs no rescan.</summary>
    internal IEnumerable<KeyValuePair<(string PresetLabel, Gender Gender, int Weight), MeasurementCacheEntry>> ListedMeasurementCache()
    {
        var excluded = GetExcludedPresetKeys();
        return excluded.Count == 0
            ? MeasurementCache
            : MeasurementCache.Where(kv => !excluded.Contains((kv.Key.PresetLabel, kv.Key.Gender)));
    }

    /// <summary>True when the measurements cache may not reflect the current key vertices /
    /// measurement definitions. Set by <see cref="MarkMeasurementCacheStale"/>; cleared
    /// after a scan repopulates the cache. Implies <see cref="ScanResultsStale"/> too —
    /// stale measurements means stale derived descriptors.</summary>
    public bool MeasurementCacheStale { get; set; } = true;

    /// <summary>True when the in-memory cache has been mutated since it was last written to disk in
    /// a way a scan won't re-persist on its own — specifically a measurement rename
    /// (<see cref="RenameMeasurementInCache"/>), which reuses cached values under a new key without
    /// touching disk. Scans persist at completion and clear this; the close-time flush
    /// (<see cref="VM_BodyTypeProfileEditor.FlushDirtyMeasurementCaches"/>) writes any profile still
    /// flagged so a rename-then-close-without-scan isn't lost. Cleared by
    /// <see cref="VM_BodyTypeProfileEditor.PersistMeasurementCacheToDisk"/> on a successful save.</summary>
    public bool MeasurementCacheDirty { get; set; }

    /// <summary>SHA256 of the body mesh's topology (per-shape vertex counts) at the moment
    /// the in-memory cache was last hydrated from disk (or last scanned). Compared against
    /// the viewer's current mesh hash at scan start: a mismatch means the loaded mesh is
    /// different from the one the cache was scanned under (e.g., the user briefly swapped
    /// body mods), so the in-memory cache is dropped for this session. The on-disk cache's
    /// snapshot is untouched — it keys by ShapeName, so the original snapshot stays
    /// available next time the user reverts. Empty when no cache has been hydrated yet.</summary>
    public string LoadedBodyMeshHash { get; set; } = "";

    /// <summary>One cache entry. Measurements stored as float? so "the evaluator could not
    /// compute this name" survives the cache as null instead of being indistinguishable
    /// from a missing key.</summary>
    public class MeasurementCacheEntry
    {
        public Dictionary<string, float?> Measurements { get; } = new(StringComparer.Ordinal);
        public bool TopologyMismatch { get; set; }
        /// <summary>SHA256 of the preset's slider values at the time this entry was scanned.
        /// Used by the disk cache (<see cref="MeasurementCacheStore"/>) to detect "the preset
        /// author shipped an update" between sessions: when the current preset's slider hash
        /// differs from this stored value, the entry is dropped and rescanned. Empty for
        /// entries that predate the disk-cache feature (treated as "needs revalidation" — a
        /// rescan will populate the hash on next scan).</summary>
        public string PresetSliderHash { get; set; } = "";
        /// <summary>Per-measurement fingerprints (SHA256 of the MeasurementDefinition + its
        /// dependent NamedKeyVertex fields) at the time each value was scanned. Parallel to
        /// <see cref="Measurements"/>: a name keying both dicts is "valid under fingerprint X";
        /// a name in <see cref="Measurements"/> but not here is from a pre-(C) scan and is
        /// treated as fingerprint-unknown (the granular-drop pass at scan start drops it
        /// conservatively so the next scan reproduces it under a known fingerprint).
        /// <para>This is what enables in-session edits to invalidate per-measurement
        /// granularly instead of the old wholesale <c>Clear()</c>: at scan start we compute
        /// current fingerprints, walk every entry, and drop only the measurement values whose
        /// stored Fp differs. Surviving entries become partial and get filled via the
        /// partial-fill scan path.</para></summary>
        public Dictionary<string, string> MeasurementFingerprints { get; } = new(StringComparer.Ordinal);
    }

    /// <summary>PropertyChanged forwarder for leaf VM edits on KeyVertices /
    /// MeasurementDefinitions — fields whose values change the numbers. Distinct from
    /// <see cref="OnScanInvalidatingChange"/>, which covers rule-only edits that don't
    /// invalidate the measurements cache.
    /// <para>
    /// Skips PropertyChanged events that <see cref="RefreshMeasurementValues"/> and the
    /// duplicate / ref-validity recomputes write back into the row themselves:
    /// <see cref="VM_MeasurementDefinition.LiveValue"/> updates on every preview refresh
    /// (clicking a row in Match Presets, navigating between weight slots, applying a new
    /// BodySlide preset), and <see cref="VM_MeasurementDefinition.HasDuplicateName"/> /
    /// <see cref="VM_MeasurementDefinition.IsRefAValid"/> through <c>IsRefDValid</c> get
    /// rewritten by the editor's own recompute methods. Reacting to those would set the
    /// scan-cache-stale flag immediately after a fresh scan, surfacing the spurious
    /// "results stale — re-scan recommended" badge on every row click.
    /// </para>
    /// <para>
    /// Mirrors the exclusion list in <see cref="OnMeasurementRowPropertyChanged"/>; keep
    /// the two in sync if new derived-from-recompute properties are added.
    /// </para></summary>
    private void OnMeasurementCacheInvalidatingChange(object? sender, PropertyChangedEventArgs e)
    {
        // Derived row properties (live value, flags, pick lists, Fody dependents) never change a fingerprint.
        if (sender is VM_MeasurementDefinition
            && (e.PropertyName == null || !MeasurementDefinitionProperties.Contains(e.PropertyName))) return;
        if (e.PropertyName == nameof(VM_MeasurementDefinition.LiveValue)) return;
        if (e.PropertyName == nameof(VM_MeasurementDefinition.HasDuplicateName)) return;
        if (e.PropertyName == nameof(VM_MeasurementDefinition.IsRefAValid)) return;
        if (e.PropertyName == nameof(VM_MeasurementDefinition.IsRefBValid)) return;
        if (e.PropertyName == nameof(VM_MeasurementDefinition.IsRefCValid)) return;
        if (e.PropertyName == nameof(VM_MeasurementDefinition.IsRefDValid)) return;
        if (e.PropertyName == nameof(VM_MeasurementDefinition.IsMeasRefAValid)) return;
        if (e.PropertyName == nameof(VM_MeasurementDefinition.IsMeasRefBValid)) return;
        // A measurement's value depends on its geometry (Kind/Axis/VertexRefs/KVs), never its name,
        // so renaming one doesn't make the numbers stale — the cache key is migrated in place by
        // VM_BodyTypeProfile.RenameMeasurementInCache. Skipping the stale flag here also keeps the
        // auto-rebuild unblocked (it bails on MeasurementCacheStale), so the "results stale" badge
        // doesn't get stuck after a rename. Guarded to measurement rows: a *key vertex* rename does
        // change which landmark a measurement resolves to, so that must still invalidate.
        if (e.PropertyName == nameof(VM_MeasurementDefinition.Name) && sender is VM_MeasurementDefinition) return;
        // Re-derive staleness (clears on an edit-then-revert) instead of latching it true. Only the
        // measurement layer is inspected — a measurement edit never re-checks rules.
        RevalidateMeasurementCacheStale();
    }

    /// <summary>Marks both the measurements cache and the derived descriptor list stale.
    /// Used for KeyVertices and MeasurementDefinition changes — the underlying numbers
    /// will differ, so any cached entry could be wrong.</summary>
    private void MarkMeasurementCacheStale()
    {
        MeasurementCacheStale = true;
        MarkScanResultsStale();
    }

    // ─────────────────────────────────────────────────────────────────────────────
    //  Smart staleness. Rather than latching a flag true on every edit, re-derive it by
    //  comparing the current definitions against the baseline the cache was last validated
    //  under, so an edit-then-revert clears the flag. The two layers are independent and each
    //  only inspects its own definitions:
    //    * Measurement-value cache (key-vertex + measurement edits) → measurement fingerprints.
    //    * Descriptor cache / ScanResults (rule edits)              → rule signature.
    // ─────────────────────────────────────────────────────────────────────────────

    /// <summary>Measurement fingerprints the cache is currently valid under (name → SHA). Captured
    /// by <see cref="CaptureMeasurementCacheBaseline"/> when the cache reaches a fully-scanned state;
    /// null until then. A current fingerprint equal to this means "unchanged since the last scan".</summary>
    private Dictionary<string, string>? _measurementCacheBaselineFps;

    /// <summary>Rule signature ScanResults were last derived under. Captured by
    /// <see cref="CaptureRuleBaseline"/> on every descriptor rebuild; null until then.</summary>
    private string? _ruleBaselineSignature;

    /// <summary>Snapshots the measurement fingerprints the cache is valid under so a later
    /// key-vertex / measurement edit can tell a real change from an edit-then-revert. Call right
    /// after the cache reaches a fully-valid state (scan completion or disk hydrate).</summary>
    public void CaptureMeasurementCacheBaseline() => _measurementCacheBaselineFps = CurrentMeasurementFingerprints();

    /// <summary>Drops the measurement baseline (e.g. after a cache purge) so staleness can't be
    /// cleared against a cache that no longer exists.</summary>
    public void ClearMeasurementCacheBaseline() => _measurementCacheBaselineFps = null;

    private Dictionary<string, string> CurrentMeasurementFingerprints()
    {
        var measModels = new List<MeasurementDefinition>(Measurements.Count);
        foreach (var m in Measurements) if (m != null) measModels.Add(m.DumpToModel());
        var kvModels = new List<NamedKeyVertex>(KeyVertices.Count);
        foreach (var k in KeyVertices) if (k != null) kvModels.Add(k.DumpToModel());
        var rgModels = new List<NamedRegion>(Regions.Count);
        foreach (var r in Regions) if (r != null) rgModels.Add(r.DumpToModel());
        return MeasurementCacheStore.ComputeAllMeasurementFingerprints(measModels, kvModels, rgModels);
    }

    /// <summary>Re-derives <see cref="MeasurementCacheStale"/> from a fingerprint comparison instead
    /// of latching it true: the cache is stale only when a current measurement's fingerprint differs
    /// from the baseline it was scanned under, so editing a key vertex or measurement and reverting
    /// it leaves the cache valid. Used by the key-vertex and measurement edit paths — never inspects
    /// rules.</summary>
    public void RevalidateMeasurementCacheStale()
    {
        using var perf = UiPerfTrace.Measure("RevalidateMeasurementCacheStale");
        bool wasStale = MeasurementCacheStale;
        bool nowStale = !IsMeasurementCacheConsistent();
        MeasurementCacheStale = nowStale;

        // Descriptors derive from the measurement values, so they must be re-derived when the values
        // actually change — or restored after a revert that undid a still-pending edit. Skip the
        // cascade only when nothing changed (e.g. editing a key vertex no measurement references), so
        // an inert edit doesn't flash "results stale".
        if (nowStale || wasStale) MarkScanResultsStale();
    }

    private bool IsMeasurementCacheConsistent()
    {
        var baseline = _measurementCacheBaselineFps;
        if (baseline == null || baseline.Count == 0) return false;
        if (MeasurementCache.Count == 0) return false;
        // Every current measurement must match the fingerprint it was cached under. A removed
        // measurement simply drops out of the current set (its now-unused cache value is harmless);
        // an added or edited one won't be in the baseline (or won't match) → stale.
        foreach (var kv in CurrentMeasurementFingerprints())
        {
            if (!baseline.TryGetValue(kv.Key, out var baseFp)
                || !string.Equals(baseFp, kv.Value, StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>Re-derives <see cref="MeasurementCacheStale"/> from the cache's actual contents
    /// (not the in-memory baseline) — used on profile selection / hydrate, where the on-disk cache
    /// may have been scanned under definitions that have since changed (e.g. a key vertex's bounding
    /// box edited and saved in a prior session). The hydrate drops the drifted values, leaving the
    /// cache incomplete, which this reports as stale. Captures the baseline when consistent so later
    /// edit-then-revert detection works; clears it otherwise.</summary>
    public void RevalidateMeasurementCacheFromContents()
    {
        bool ok = IsMeasurementCacheCompleteAndCurrent();
        MeasurementCacheStale = !ok;
        if (ok) CaptureMeasurementCacheBaseline();
        else ClearMeasurementCacheBaseline();
    }

    /// <summary>Cache entries the staleness checks judge: those of presets a scan of this profile actually
    /// measures. Hidden-and-disabled presets, and presets outside this profile's body type (or no longer
    /// in the BodySlides menu at all), are left out, since no scan would ever refresh them — see
    /// <see cref="MeasurementCacheStore.EntriesSubjectToScan"/>.</summary>
    private IEnumerable<MeasurementCacheEntry> EntriesSubjectToScan()
        => MeasurementCacheStore.EntriesSubjectToScan(
            MeasurementCache,
            _parent?.GetExcludedPresetKeys(),
            _parent?.GetScanTargetPresetKeys(BodyTypeName));

    /// <summary>True when every scanned cache entry already holds every currently-defined measurement keyed
    /// under a fingerprint matching the current definition (vertex + measurement defs). Walks the
    /// cache, so it is meant for load-time validation, not per-edit checks. Only inspects existing
    /// entries — a slice that was never scanned isn't "incomplete", but a slice missing a now-drifted
    /// measurement <i>key</i> is.
    /// <para>A present key whose <c>Value</c> is null is <b>current, not incomplete</b>: null is a
    /// valid terminal scan result ("the evaluator ran but produced no number for this preset/weight"
    /// — e.g. a missing vertex or a near-zero ratio denominator), stored deliberately with its
    /// fingerprint. Treating it as incomplete flagged the whole cache stale on every reload for any
    /// measurement that is uncomputable on even one preset — a false positive a re-scan can't clear
    /// (the value comes back null). Currency is decided by the fingerprint, never the value.</para></summary>
    private bool IsMeasurementCacheCompleteAndCurrent()
    {
        if (MeasurementCache.Count == 0) return false;
        var current = CurrentMeasurementFingerprints();
        foreach (var entry in EntriesSubjectToScan())
        {
            if (entry?.Measurements == null) return false;
            // Per-entry decision lives in MeasurementCacheStore so it's unit-testable without the VM.
            // A present key with a null value is current (valid scanned result); only a missing key
            // or a drifted/absent fingerprint is not-current.
            if (!MeasurementCacheStore.EntryHasAllCurrentMeasurements(
                    current, entry.Measurements, entry.MeasurementFingerprints))
                return false;
        }
        return true;
    }

    /// <summary>True when every one of <paramref name="slices"/> is cached and holds every currently
    /// defined measurement under a current fingerprint (the per-entry test of
    /// <see cref="IsMeasurementCacheCompleteAndCurrent"/>), regardless of the rest of the cache. A slice
    /// with no cache entry is not current. Backs the annotation queue's worklist-only scan, which lets a
    /// worklist be served while presets outside it are still stale.</summary>
    internal bool AreSlicesCurrent(IEnumerable<(string PresetLabel, Gender Gender, int Weight)> slices)
    {
        var current = CurrentMeasurementFingerprints();
        foreach (var key in slices)
        {
            if (!MeasurementCache.TryGetValue(key, out var entry) || entry?.Measurements == null) return false;
            if (!MeasurementCacheStore.EntryHasAllCurrentMeasurements(current, entry.Measurements, entry.MeasurementFingerprints))
                return false;
        }
        return true;
    }

    /// <summary>Human-readable explanation of which part of the cache fingerprint is out of date,
    /// for the Match Presets "stale" badge. Distinguishes the measurement layer (key vertices /
    /// measurement definitions / regions — named per drifted measurement) from the rule layer
    /// (scoring rules changed but the measurement values are still valid). Empty when nothing is
    /// stale. The measurement layer takes precedence because it implies the rule layer too.</summary>
    public string DescribeStaleReason()
    {
        if (MeasurementCacheStale)
        {
            if (MeasurementCache.Count == 0) return "measurements not yet scanned";
            var drift = DescribeMeasurementDrift();
            return drift.Length > 0 ? drift : "measurement definitions changed";
        }
        if (ScanResultsStale) return "scoring rules changed";
        return "";
    }

    /// <summary>Diffs the current measurement fingerprints against the baseline the cache was last
    /// validated under (or, when no in-memory baseline exists — e.g. just after a fresh profile load
    /// or a purge — against the cache's own stored per-entry fingerprints) and names the measurements
    /// whose definition, or a key vertex / region they reference, drifted. Because each measurement's
    /// fingerprint embeds its dependent vertices/region, a key-vertex edit surfaces here under the
    /// measurement(s) that use it. Caps the name list so the toolbar badge stays short.</summary>
    private string DescribeMeasurementDrift()
    {
        var current = CurrentMeasurementFingerprints();
        var changed = new List<string>();
        var added = new List<string>();
        var removed = new List<string>();
        var incomplete = new List<string>();

        var baseline = _measurementCacheBaselineFps;
        if (baseline != null && baseline.Count > 0)
        {
            foreach (var kv in current)
            {
                if (!baseline.TryGetValue(kv.Key, out var b)) added.Add(kv.Key);
                else if (!string.Equals(b, kv.Value, StringComparison.Ordinal)) changed.Add(kv.Key);
            }
            foreach (var name in baseline.Keys)
                if (!current.ContainsKey(name)) removed.Add(name);
        }
        else
        {
            // No in-memory baseline: classify each current measurement against the cache entries'
            // own stored fingerprints. A fingerprint that differs is genuinely "changed" (a definition
            // edit); one that's simply absent or value-less in some entry is "not yet scanned" — an
            // incomplete cache, not a definition change. Conflating the two is misleading (the user
            // sees "changed" for measurements they never touched — e.g. a partial cache holding only
            // one measurement), so they're reported with distinct verbs.
            var judged = EntriesSubjectToScan().ToList();
            foreach (var kv in current)
            {
                bool mismatch = false, missing = false;
                foreach (var entry in judged)
                {
                    if (entry == null) continue;
                    // A present key with a null value is a valid scanned result (see
                    // IsMeasurementCacheCompleteAndCurrent), so only a genuinely absent key — or an
                    // absent/empty per-entry fingerprint — counts as "not yet scanned".
                    if (!entry.Measurements.ContainsKey(kv.Key)
                        || !entry.MeasurementFingerprints.TryGetValue(kv.Key, out var fp)
                        || string.IsNullOrEmpty(fp))
                    {
                        missing = true;
                    }
                    else if (!string.Equals(fp, kv.Value, StringComparison.Ordinal))
                    {
                        mismatch = true;
                    }
                }
                if (mismatch) changed.Add(kv.Key);
                else if (missing) incomplete.Add(kv.Key);
            }
        }

        var parts = new List<string>();
        if (changed.Count > 0) parts.Add(FormatDriftedNames(changed, "changed"));
        if (added.Count > 0) parts.Add(FormatDriftedNames(added, "added"));
        if (removed.Count > 0) parts.Add(FormatDriftedNames(removed, "removed"));
        if (incomplete.Count > 0) parts.Add(FormatDriftedNames(incomplete, "not yet scanned"));
        return string.Join("; ", parts);
    }

    private static string FormatDriftedNames(List<string> names, string verb)
    {
        const int cap = 3;
        var shown = names.Count <= cap ? names : names.GetRange(0, cap);
        var quoted = string.Join(", ", shown.ConvertAll(n => $"'{n}'"));
        var extra = names.Count > cap ? $" +{names.Count - cap} more" : "";
        var noun = names.Count == 1 ? "measurement" : "measurements";
        return $"{noun} {quoted}{extra} {verb}";
    }

    /// <summary>Snapshots the rule signature the current ScanResults were derived under. Called from
    /// <see cref="RebuildScanResultsFromCache"/>.</summary>
    public void CaptureRuleBaseline() => _ruleBaselineSignature = ComputeRuleSignature();

    /// <summary>Marks ScanResults stale on a genuine rule change, but no-ops when the rules match
    /// what the descriptors were last derived under (an edit-then-revert). Used by the rule edit
    /// paths — never inspects measurements or key vertices.</summary>
    public void RevalidateRulesStale()
    {
        if (_ruleBaselineSignature != null
            && string.Equals(ComputeRuleSignature(), _ruleBaselineSignature, StringComparison.Ordinal))
        {
            return;
        }
        MarkScanResultsStale();
    }

    /// <summary>Compact structural signature of every rule (the fields <see cref="MeasurementMath.RuleMatches"/>
    /// consumes), used to detect "rules reverted to the last-derived state". Order-sensitive; cheap
    /// for the rule counts a profile holds.</summary>
    private string ComputeRuleSignature()
    {
        var sb = new System.Text.StringBuilder();
        foreach (var r in Rules)
        {
            if (r == null) continue;
            sb.Append("R").Append(r.DescriptorCategory).Append('\u001f').Append(r.DescriptorValue)
              .Append('\u001f').Append((int)r.Gender).Append('\u001f').Append(r.IsDraft ? '1' : '0').Append('\n');
            foreach (var g in r.Groups)
            {
                if (g == null) continue;
                sb.Append("G").Append(g.IsDisabled ? '1' : '0').Append('\n');
                foreach (var c in g.Conditions)
                {
                    if (c == null) continue;
                    sb.Append("C").Append((int)c.Kind).Append('\u001f')
                      .Append(c.MeasurementName ?? "").Append('\u001f')
                      .Append((int)c.Comparator).Append('\u001f')
                      .Append(c.Value.ToString("R", System.Globalization.CultureInfo.InvariantCulture)).Append('\u001f')
                      .Append(c.RefCategory ?? "").Append('\u001f')
                      .Append(c.RefValue ?? "").Append('\u001f')
                      .Append(c.Negate ? '1' : '0').Append('\n');
                }
            }
        }
        return sb.ToString();
    }

    /// <summary>Migrates cached measurement values when a measurement is renamed, so a pure rename
    /// does not force the next scan to recompute the value. A measurement's number is a function of
    /// its geometry (Kind, Axis, VertexRefs, and the referenced key vertices) — never its name — so
    /// every cached entry's value under <paramref name="oldName"/> is exactly the value it would
    /// have under <paramref name="newName"/>. For each cached entry we move the value to the new
    /// key and restamp its per-measurement fingerprint to the renamed definition's fingerprint, so
    /// the scan-start granular-validation pass (which keys by name + fingerprint) keeps it instead
    /// of dropping it as "no tracked fingerprint" and recomputing.
    /// <para>No-ops on the load-time name set (empty <paramref name="oldName"/>), a no-op rename,
    /// or an empty cache. The renamed values persist to disk on the next scan/cache save (the
    /// established persist point), which re-stamps them with the current fingerprint set.</para></summary>
    public void RenameMeasurementInCache(string? oldName, string? newName, VM_MeasurementDefinition definition)
    {
        var oldKey = oldName?.Trim() ?? "";
        var newKey = newName?.Trim() ?? "";
        if (definition == null) return;
        if (oldKey.Length == 0 || newKey.Length == 0) return;
        if (string.Equals(oldKey, newKey, StringComparison.Ordinal)) return;
        if (MeasurementCache.Count == 0) return;

        // The reused value is valid under the renamed definition, so stamp it with that
        // definition's fingerprint (same hash the next scan computes for the new name).
        var kvMap = new Dictionary<string, NamedKeyVertex>(StringComparer.Ordinal);
        foreach (var kvVm in KeyVertices)
        {
            if (kvVm == null) continue;
            var model = kvVm.DumpToModel();
            var n = model.Name?.Trim() ?? "";
            if (n.Length == 0) continue;
            if (!kvMap.ContainsKey(n)) kvMap[n] = model; // first-row-wins, matching the evaluator
        }
        var rgMap = new Dictionary<string, NamedRegion>(StringComparer.Ordinal);
        foreach (var rgVm in Regions)
        {
            if (rgVm == null) continue;
            var model = rgVm.DumpToModel();
            var rn = model.Name?.Trim() ?? "";
            if (rn.Length == 0) continue;
            if (!rgMap.ContainsKey(rn)) rgMap[rn] = model; // first-row-wins, matching the evaluator
        }
        var measMap = MeasurementCacheStore.MeasurementsByName(Measurements.Select(m => m.DumpToModel()));
        string newFp = MeasurementCacheStore.ComputeMeasurementFingerprint(definition.DumpToModel(), kvMap, rgMap, measMap);

        int moved = 0;
        foreach (var entry in MeasurementCache.Values)
        {
            if (entry?.Measurements == null) continue;
            if (!entry.Measurements.TryGetValue(oldKey, out var value)) continue;

            // Don't clobber a genuinely different measurement that already owns the new name
            // (duplicate names resolve first-row-wins) — keep the incumbent, just drop the orphan.
            if (!entry.Measurements.ContainsKey(newKey))
            {
                entry.Measurements[newKey] = value;
                entry.MeasurementFingerprints[newKey] = newFp;
                moved++;
            }
            entry.Measurements.Remove(oldKey);
            entry.MeasurementFingerprints.Remove(oldKey);
        }

        // Keep the staleness baseline aligned with the renamed cache: the fingerprint embeds the
        // name, so without this a later edit-then-revert would compare a new-name fingerprint
        // against a baseline that still keys the old name and never clear the stale flag.
        if (_measurementCacheBaselineFps != null && _measurementCacheBaselineFps.Remove(oldKey))
        {
            _measurementCacheBaselineFps[newKey] = newFp;
        }

        if (moved > 0)
        {
            // The in-memory cache now diverges from disk; flag it so the close-time flush writes
            // it even if the user never runs another scan this session.
            MeasurementCacheDirty = true;
            _parent?.LogMeasurementCacheRename(oldKey, newKey, moved);
        }
    }

    /// <summary>Cascades a measurement rename into the rules: every Measurement-kind condition that
    /// referenced <paramref name="oldName"/> is repointed at <paramref name="newName"/> so the rule
    /// keeps matching the (now renamed) measurement instead of silently referencing a name that no
    /// longer exists. Comparison is trimmed-ordinal to match the evaluator's name resolution; the
    /// condition is rewritten to the trimmed new name. Setting each condition's name flows through
    /// the normal scan-invalidation + ref-validity hooks, so the matching-presets list and the
    /// red "unknown measurement" highlight refresh on their own.</summary>
    public void RenameMeasurementInRules(string? oldName, string? newName)
    {
        var oldKey = oldName?.Trim() ?? "";
        var newKey = newName?.Trim() ?? "";
        if (oldKey.Length == 0 || newKey.Length == 0) return;
        if (string.Equals(oldKey, newKey, StringComparison.Ordinal)) return;

        int updated = 0;
        foreach (var rule in Rules)
        {
            if (rule?.Groups == null) continue;
            foreach (var g in rule.Groups)
            {
                if (g?.Conditions == null) continue;
                foreach (var c in g.Conditions)
                {
                    if (c == null || c.Kind != MeasurementConditionKind.Measurement) continue;
                    if (!string.Equals((c.MeasurementName ?? "").Trim(), oldKey, StringComparison.Ordinal)) continue;
                    c.MeasurementName = newKey;
                    updated++;
                }
            }
        }

        if (updated > 0) _parent?.LogMeasurementRuleRename(oldKey, newKey, updated);
        RenameMeasurementInRatioOperands(oldKey, newKey);
    }

    // ─────────────────────────────────────────────────────────────────────────────
    //  Rules-tab tree state. RuleTreeCategories mirrors AvailableDescriptors
    //  (TemplateDescriptors) grouped by Category; SelectedRuleTreeNode drives
    //  FilteredRules on the right pane. Tree rebuilds on Rules CollectionChanged
    //  or on a per-rule Descriptor PropertyChanged (Category or Value), and on
    //  AvailableDescriptors CollectionChanged.
    // ─────────────────────────────────────────────────────────────────────────────

    /// <summary>Drives <see cref="RefreshFilteredRules"/> when the selection changes.
    /// Fody emits PropertyChanged for SelectedRuleTreeNode automatically; this is the
    /// hand-written reaction.</summary>
    private void OnSelectedRuleTreeNodeChanged() => RefreshFilteredRules();

    private void HookRuleForTreeRebuild(VM_MeasurementRule rule)
    {
        if (rule == null) return;
        rule.PropertyChanged += OnRuleDescriptorChanged;
    }

    private void UnhookRuleForTreeRebuild(VM_MeasurementRule rule)
    {
        if (rule == null) return;
        rule.PropertyChanged -= OnRuleDescriptorChanged;
    }

    private void OnRuleDescriptorChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        // Only DescriptorCategory / DescriptorValue changes reshape the tree (the rule moves
        // to a different branch). Everything else (IsDraft, predicate edits, etc.) leaves
        // the tree structure alone, so skip the rebuild for noise reduction.
        if (e.PropertyName != nameof(VM_MeasurementRule.DescriptorCategory)
            && e.PropertyName != nameof(VM_MeasurementRule.DescriptorValue)) return;
        RebuildRuleTree();
        RefreshFilteredRules();
    }

    /// <summary>Rebuilds <see cref="RuleTreeCategories"/> from
    /// <c>_parent.AvailableDescriptors</c> (TemplateDescriptors) and recomputes per-node
    /// rule counts. Preserves the currently-selected node by (Category, Value) match where
    /// possible so the right pane doesn't jump when an unrelated rule is added/removed.</summary>
    public void RebuildRuleTree()
    {
        using var perf = UiPerfTrace.Measure("RebuildRuleTree");
        // Remember selection so we can restore by (Cat, Val) after rebuild.
        string selCat = "", selVal = "";
        bool selWasValueLevel = false;
        switch (SelectedRuleTreeNode)
        {
            case VM_RuleTreeValueNode v:
                selCat = v.Category; selVal = v.Value; selWasValueLevel = true; break;
            case VM_RuleTreeCategoryNode c:
                selCat = c.Category; break;
        }

        // Count rules per (Cat, Val). Includes Descriptors that aren't in TemplateDescriptors
        // (orphan rules) so we can surface them via TotalRuleCount; the tree itself still only
        // shows TemplateDescriptor-backed nodes.
        var perPairCount = new Dictionary<(string Cat, string Val), int>();
        foreach (var r in Rules)
        {
            if (r == null) continue;
            var key = (r.DescriptorCategory ?? "", r.DescriptorValue ?? "");
            perPairCount.TryGetValue(key, out int cur);
            perPairCount[key] = cur + 1;
        }

        // Group AvailableDescriptors by category. Categories are alphabetical; values keep the order of the
        // Descriptors menu (TemplateDescriptors), so a scale such as Flat, Small, Medium, Large reads in order.
        var byCategory = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var d in _parent.AvailableDescriptors)
        {
            if (d == null || string.IsNullOrEmpty(d.Category) || string.IsNullOrEmpty(d.Value)) continue;
            if (!byCategory.TryGetValue(d.Category, out var values))
            {
                values = new List<string>();
                byCategory[d.Category] = values;
            }
            if (!values.Contains(d.Value, StringComparer.Ordinal)) values.Add(d.Value);
        }

        RuleTreeCategories.Clear();
        VM_RuleTreeCategoryNode? restoredCategoryNode = null;
        VM_RuleTreeValueNode? restoredValueNode = null;

        foreach (var kv in byCategory)
        {
            var catNode = new VM_RuleTreeCategoryNode(this, kv.Key);
            int catTotal = 0;
            foreach (var val in kv.Value)
            {
                int count = perPairCount.TryGetValue((kv.Key, val), out var c) ? c : 0;
                catTotal += count;
                var valNode = new VM_RuleTreeValueNode(this, kv.Key, val) { RuleCount = count };
                catNode.Values.Add(valNode);
                if (selWasValueLevel
                    && string.Equals(selCat, kv.Key, StringComparison.Ordinal)
                    && string.Equals(selVal, val, StringComparison.Ordinal))
                {
                    restoredValueNode = valNode;
                }
            }
            catNode.RuleCount = catTotal;
            RuleTreeCategories.Add(catNode);
            if (!selWasValueLevel && string.Equals(selCat, kv.Key, StringComparison.Ordinal))
            {
                restoredCategoryNode = catNode;
            }
        }

        // Restore selection. Setting SelectedRuleTreeNode fires OnSelectedRuleTreeNodeChanged,
        // which refreshes FilteredRules — caller doesn't need to invoke it again.
        if (restoredValueNode != null) SelectedRuleTreeNode = restoredValueNode;
        else if (restoredCategoryNode != null) SelectedRuleTreeNode = restoredCategoryNode;
        // If the selected (Cat, Val) was removed (e.g. TemplateDescriptor deleted), drop the
        // selection rather than pointing at a stale instance.
        else if (SelectedRuleTreeNode != null) SelectedRuleTreeNode = null;
    }

    /// <summary>Refreshes <see cref="FilteredRules"/> based on the current
    /// <see cref="SelectedRuleTreeNode"/>. Category-level selection includes every rule
    /// whose Descriptor.Category matches; Value-level selection narrows to that
    /// (Category, Value). Null selection clears the list.
    /// <para>Also re-derives <see cref="SelectedNodeMatchingPresets"/> so the matching-preset
    /// list at the bottom of the right pane tracks the selected node — both edges (tree
    /// click, rule descriptor edit that re-groups under a different node) flow through
    /// here, so chaining the call keeps the two views in lock-step.</para></summary>
    public void RefreshFilteredRules()
    {
        using var perf = UiPerfTrace.Measure("RefreshFilteredRules");
        FilteredRules.Clear();
        switch (SelectedRuleTreeNode)
        {
            case VM_RuleTreeValueNode v:
                foreach (var r in Rules)
                {
                    if (r == null) continue;
                    if (string.Equals(r.DescriptorCategory, v.Category, StringComparison.Ordinal)
                        && string.Equals(r.DescriptorValue, v.Value, StringComparison.Ordinal))
                    {
                        FilteredRules.Add(r);
                    }
                }
                break;
            case VM_RuleTreeCategoryNode c:
                foreach (var r in Rules)
                {
                    if (r == null) continue;
                    if (string.Equals(r.DescriptorCategory, c.Category, StringComparison.Ordinal))
                    {
                        FilteredRules.Add(r);
                    }
                }
                break;
        }
        RefreshSelectedNodeMatchingPresets();
    }

    /// <summary>Rebuilds <see cref="SelectedNodeMatchingPresets"/> from the current
    /// <see cref="ScanResults"/> + <see cref="MeasurementCache"/> for the rules under
    /// <see cref="SelectedRuleTreeNode"/>. Driven by:
    /// <list type="bullet">
    /// <item><description>Tree-node selection change (via <see cref="RefreshFilteredRules"/>).</description></item>
    /// <item><description>Rule descriptor edit that re-groups a rule under a different node
    /// (same path).</description></item>
    /// <item><description>Editor-side auto-rebuild after a rule edit (the editor calls this
    /// directly after <see cref="RebuildScanResultsFromCache"/>).</description></item>
    /// </list>
    /// <para>Predicate: a Value node passes any slice whose match list contains the exact
    /// (Category, Value); a Category node passes any slice whose match list contains any
    /// value in the Category. Empty when the cache is stale, no scan has run, or no rules
    /// live under the node — see <see cref="SelectedNodeMatchingStatus"/>.</para>
    /// <para>Measurement display is composed once per row from the union of measurement
    /// names referenced by any Measurement-kind condition under <see cref="FilteredRules"/>,
    /// looked up against the slice's cached values (missing values render as "name=—" so
    /// the user notices the gap).</para></summary>
    public void RefreshSelectedNodeMatchingPresets()
    {
        using var perf = UiPerfTrace.Measure("RefreshSelectedNodeMatchingPresets");
        // Keep the measurement-line overlay in step with the in-view rules while the toggle is on
        // (node changes, live condition edits). When off we leave the overlay alone — the toggle's
        // own handler does the one-shot clear so we don't churn the highlight every keystroke.
        if (ShowRuleNodeMeasurements) RefreshRuleNodeMeasurementOverlay();

        // A temp-edit session takes over this list to show the green/red conform-diff for the
        // branch's parent rule, independent of the selected tree node / scan-cache freshness.
        if (TempEditBranch != null)
        {
            RefreshTempEditDiff();
            return;
        }

        RefreshRuleNodeSortOptions(FilteredRules);

        if (SelectedRuleTreeNode == null)
        {
            // Genuinely nothing to show — clear any rows left from a previously-selected node.
            ClearMatchingPresets();
            SelectedNodeMatchingStatus = "Select a node in the descriptor tree to see matching presets.";
            return;
        }
        if (ScanResultsStale)
        {
            // Don't blank the list on a transient stale flip (e.g. previewing a preset re-resolves
            // BoundingBox key vertices, or a mid-edit before the auto-rebuild): keep the last good
            // rows so the ListBox's scroll position and selection survive. The pending auto-rebuild
            // reconciles them once the cache is valid; if it can't run, the rows are still accurate
            // for the unchanged rules.
            SelectedNodeMatchingStatus = SelectedNodeMatchingPresets.Count > 0
                ? $"{SelectedNodeMatchingPresets.Count} matching (preset, weight) slice(s) — refreshing…"
                : "Scan cache is stale — open Match Presets and re-scan to refresh this list.";
            return;
        }
        if (ScanResults.Count == 0)
        {
            ClearMatchingPresets();
            SelectedNodeMatchingStatus = "No scan results cached yet. Run a scan from the Match Presets tab.";
            return;
        }

        // Resolve the descriptor predicate (Value-level: exact (Cat, Val); Category-level: any
        // (Cat, *)) and the measurement-name set we want to display per row (union across every
        // Measurement-kind condition of every rule under the selected node).
        string nodeCategory = "";
        string nodeValue = "";
        bool isValueLevel = false;
        switch (SelectedRuleTreeNode)
        {
            case VM_RuleTreeValueNode v:
                nodeCategory = v.Category ?? "";
                nodeValue = v.Value ?? "";
                isValueLevel = true;
                break;
            case VM_RuleTreeCategoryNode c:
                nodeCategory = c.Category ?? "";
                break;
        }

        // Same resolution the "Show Measurements" overlay uses, so the lines drawn on the model
        // and the "name=value" text under each row always name the same measurements — including
        // on a Category-default node, whose own rule set is empty and which therefore falls back
        // to every other rule in the Category.
        var displayNames = VM_BodyTypeProfileEditor.CollectDescriptorMeasurementNames(
            Rules, nodeCategory, isValueLevel ? nodeValue : "",
            GetDefaultValueForCategory(nodeCategory));

        // Closest-assignment scoring context, resolved once for the whole list. The sigma
        // table is a population statistic shared by every row, and the rule / defaults
        // snapshots don't change mid-refresh. All three stay null while the toggle is off so
        // the default path costs exactly what it did before.
        Dictionary<string, double> closestStdDevs = null;
        List<VM_MeasurementRule> closestAllRules = null;
        IReadOnlyDictionary<string, string> closestDefaults = null;
        if (ShowRuleNodeClosestAssignment)
        {
            closestStdDevs = VM_BodyTypeProfileEditor.ComputeStdDevsForAllRules(this);
            closestAllRules = Rules.ToList();
            closestDefaults = GetDefaultValuesByCategory();
        }

        // Walk scan results in the same (Gender, Preset, Weight) order Match Presets uses so
        // the two lists feel consistent to navigate. Rows are staged in a list and handed to
        // PopulateMatchingPresets, which applies the user's chosen sort before display.
        var rows = new List<VM_RuleNodeMatchRow>();
        int matches = 0;
        var excluded = GetExcludedPresetKeys();
        foreach (var kv in ScanResults
                     .Where(p => !excluded.Contains((p.Key.PresetLabel, p.Key.Gender)))
                     .OrderBy(p => p.Key.Gender)
                     .ThenBy(p => p.Key.PresetLabel, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(p => p.Key.Weight))
        {
            var sigs = kv.Value;
            if (sigs == null || sigs.Count == 0) continue;
            bool descriptorPasses = false;
            // Value the slice actually holds in the node's Category — the node's own value at
            // Value level, but whichever value passed the Category-level predicate when the
            // user selected a Category node, so the rival is measured against what this row
            // really is rather than an arbitrary sibling.
            string assignedValue = "";
            foreach (var d in sigs)
            {
                if (d == null) continue;
                if (!string.Equals(d.Category, nodeCategory, StringComparison.Ordinal)) continue;
                if (isValueLevel && !string.Equals(d.Value, nodeValue, StringComparison.Ordinal)) continue;
                descriptorPasses = true;
                assignedValue = d.Value ?? "";
                break;
            }
            if (!descriptorPasses) continue;

            string measurementsDisplay = "";
            if (displayNames.Count > 0)
            {
                if (MeasurementCache.TryGetValue(kv.Key, out var entry) && entry?.Measurements != null)
                {
                    var parts = new List<string>(displayNames.Count);
                    foreach (var n in displayNames)
                    {
                        // Missing-value sentinel rather than skipping so the row's number of
                        // columns stays constant — easier to scan visually.
                        if (entry.Measurements.TryGetValue(n, out var v) && v.HasValue)
                            parts.Add(n + "=" + v.Value.ToString("F2", System.Globalization.CultureInfo.InvariantCulture));
                        else
                            parts.Add(n + "=—");
                    }
                    measurementsDisplay = string.Join("  ", parts);
                }
                else
                {
                    measurementsDisplay = "(no cached measurements for this slice)";
                }
            }

            rows.Add(new VM_RuleNodeMatchRow(
                kv.Key.PresetLabel, kv.Key.Gender, kv.Key.Weight, measurementsDisplay)
            {
                ClosestAssignmentDisplay = ShowRuleNodeClosestAssignment
                    ? VM_BodyTypeProfileEditor.BuildClosestAssignmentSuffix(
                        this, nodeCategory, assignedValue, kv.Key, closestStdDevs,
                        closestAllRules, closestDefaults)
                    : "",
            });
            matches++;
        }

        PopulateMatchingPresets(rows);

        if (matches == 0)
        {
            string scope = isValueLevel
                ? ("'" + nodeCategory + ":" + nodeValue + "'")
                : ("'" + nodeCategory + "'");
            SelectedNodeMatchingStatus = "No presets in the scan cache currently match " + scope + ".";
        }
        else
        {
            SelectedNodeMatchingStatus = matches + " matching (preset, weight) slice(s).";
        }
    }

    // ─────────────────────────────────────────────────────────────────────────────
    //  Per-branch "Temp Edits" session. While active, the matching-presets list shows
    //  the conform-diff for TempEditBranch's parent rule: rows that newly conform are
    //  prefixed "+ " (green), rows that no longer conform "- " (red), unchanged rows
    //  plain. The baseline is captured when the session begins; the live set is
    //  recomputed from the in-memory MeasurementCache on every condition edit (the same
    //  scan-invalidation signal that drives the auto-rebuild also re-runs
    //  RefreshSelectedNodeMatchingPresets, which dispatches here while a session is open).
    // ─────────────────────────────────────────────────────────────────────────────

    /// <summary>The branch currently in temp-edit mode, or null when no session is open.
    /// Set only by <see cref="BeginTempEdit"/> / <see cref="SaveTempEdit"/> / <see cref="DiscardTempEdit"/>.</summary>
    public VM_AndGatedMeasurementGroup? TempEditBranch { get; private set; }

    /// <summary>Branch model captured at session start so Discard can revert the live edits.</summary>
    private AndGatedMeasurementGroup? _tempEditBranchSnapshot;

    /// <summary>Set of slices the parent rule conformed to at session start — the diff baseline.</summary>
    private HashSet<(string PresetLabel, Gender Gender, int Weight)>? _tempEditOriginalMatches;

    /// <summary>Starts a temp-edit session on <paramref name="branch"/>: snapshots the branch's
    /// conditions (for Discard) and the parent rule's current conforming-slice set (the diff
    /// baseline), then flips the matching-presets list into diff mode. Any session already open on
    /// a different branch is discarded first — only one branch is in temp-edit mode at a time.</summary>
    public void BeginTempEdit(VM_AndGatedMeasurementGroup branch)
    {
        if (branch == null) return;
        if (TempEditBranch != null && !ReferenceEquals(TempEditBranch, branch))
            DiscardTempEdit(TempEditBranch);

        var ruleModel = branch.ParentRule?.DumpToModel();
        var profileModel = DumpToModel();
        _tempEditOriginalMatches = ComputeRuleMatchSet(ruleModel, profileModel);
        _tempEditBranchSnapshot = branch.DumpToModel();

        TempEditBranch = branch;
        branch.IsTempEditing = true;
        RefreshSelectedNodeMatchingPresets();
    }

    /// <summary>Ends the session, keeping the live edits. The edits were already applied to the VM
    /// as the user typed (and have flipped the scan cache stale via the normal hooks), so Save just
    /// tears down the session and returns the list to its normal node-scoped view.</summary>
    public void SaveTempEdit(VM_AndGatedMeasurementGroup branch)
    {
        if (branch == null || !ReferenceEquals(TempEditBranch, branch)) return;
        EndTempEditSession(branch);
    }

    /// <summary>Ends the session, reverting the branch's conditions to the start-of-session
    /// snapshot.</summary>
    public void DiscardTempEdit(VM_AndGatedMeasurementGroup branch)
    {
        if (branch == null || !ReferenceEquals(TempEditBranch, branch)) return;
        var snapshot = _tempEditBranchSnapshot;
        // Tear the session down first so the intermediate RefreshSelectedNodeMatchingPresets calls
        // fired by RestoreFrom's CollectionChanged hooks render the normal list, not a diff against
        // a baseline we're about to discard.
        EndTempEditSession(branch);
        if (snapshot != null) branch.RestoreFrom(snapshot);
    }

    private void EndTempEditSession(VM_AndGatedMeasurementGroup branch)
    {
        branch.IsTempEditing = false;
        TempEditBranch = null;
        _tempEditBranchSnapshot = null;
        _tempEditOriginalMatches = null;
        RefreshSelectedNodeMatchingPresets();
    }

    /// <summary>Set of (preset, gender, weight) slices in the measurement cache for which
    /// <paramref name="ruleModel"/> matches. Honors the rule's gender filter and supplies each
    /// slice's full derived-descriptor set — plus the slice's external seed (live slider labels +
    /// stored manual/library annotations), mirroring the evaluator — as the matched-descriptor
    /// context, so DescriptorRef (aggregator) conditions resolve. <paramref name="profileModel"/>
    /// reflects the live edits, so the result tracks whatever the user has typed.</summary>
    private HashSet<(string PresetLabel, Gender Gender, int Weight)> ComputeRuleMatchSet(
        MeasurementRule? ruleModel, BodyTypeProfile profileModel)
    {
        var set = new HashSet<(string, Gender, int)>();
        if (ruleModel == null) return set;
        var seedContext = _parent?.BuildExternalDescriptorSeedContext();
        foreach (var kv in ListedMeasurementCache())
        {
            var entry = kv.Value;
            if (entry?.Measurements == null) continue;
            if (!BodySlideMeasurementEvaluator.RuleGenderMatches(ruleModel.Gender, kv.Key.Gender)) continue;

            var floats = new Dictionary<string, float>(entry.Measurements.Count, StringComparer.Ordinal);
            foreach (var m in entry.Measurements)
                if (m.Value.HasValue) floats[m.Key] = m.Value.Value;

            var derived = DeriveDescriptorsFor(kv.Key, profileModel, includeDrafts: true, seedContext);
            var matched = new HashSet<(string Category, string Value)>();
            foreach (var d in derived)
                if (d != null) matched.Add((d.Category, d.Value));
            // The seeds gate the derivation above AND must be visible to the tested rule's own
            // DescriptorRef conditions here (the evaluator's matched set = seeds + rule matches
            // + materialized defaults; `derived` covers only the latter two).
            foreach (var ext in GetExternalDescriptorsFor(kv.Key, seedContext)) matched.Add(ext);

            if (MeasurementMath.RuleMatches(ruleModel, floats, matched, seedContext?.SliderSampleFor(kv.Key))) set.Add(kv.Key);
        }
        return set;
    }

    /// <summary>Rebuilds the matching-presets list as a conform-diff for the active temp-edit
    /// branch's parent rule. Computes the current conforming set from the live (edited) rule and
    /// diffs it against <see cref="_tempEditOriginalMatches"/>: union of both, each row tagged
    /// Added / Removed / Unchanged. Drives off the in-memory <see cref="MeasurementCache"/>
    /// directly (not <see cref="ScanResults"/>), so it stays live while the scan cache is flagged
    /// stale by the edits.</summary>
    private void RefreshTempEditDiff()
    {
        var branch = TempEditBranch;
        var rule = branch?.ParentRule;
        if (branch == null || rule == null)
        {
            ClearMatchingPresets();
            SelectedNodeMatchingStatus = "Temp edit preview unavailable.";
            return;
        }
        // Sort dropdown scoped to the rule being temp-edited: its referenced metrics list first.
        RefreshRuleNodeSortOptions(new[] { rule });
        if (MeasurementCacheStale || MeasurementCache.Count == 0)
        {
            ClearMatchingPresets();
            SelectedNodeMatchingStatus = "Temp edit preview unavailable — measurement cache is empty or stale. "
                + "Run a scan from the Match Presets tab.";
            return;
        }

        var ruleModel = rule.DumpToModel();
        var profileModel = DumpToModel();
        var current = ComputeRuleMatchSet(ruleModel, profileModel);
        var original = _tempEditOriginalMatches ?? new HashSet<(string, Gender, int)>();

        // Measurement columns to display per row: union of every Measurement-kind condition name
        // across the rule's branches (same idea as the node-scoped list, scoped to this rule).
        var displayNames = new List<string>();
        VM_BodyTypeProfileEditor.AccumulateMeasurementNames(
            new[] { rule }, displayNames, new HashSet<string>(StringComparer.Ordinal));

        var union = new HashSet<(string PresetLabel, Gender Gender, int Weight)>(current);
        union.UnionWith(original);

        // Closest-assignment context, scoped to the temp-edited rule's own descriptor (the
        // node concept doesn't apply during a session). Resolved once for the whole list;
        // left null while the toggle is off. Note the rivals are scored against the *saved*
        // rules — the live edits aren't in Rules until the session is saved — so the suffix
        // reads as "where this slice stood before the edit", which is the baseline the
        // green/red diff is already showing it against.
        Dictionary<string, double> closestStdDevs = null;
        List<VM_MeasurementRule> closestAllRules = null;
        IReadOnlyDictionary<string, string> closestDefaults = null;
        string tempCategory = rule.DescriptorCategory ?? "";
        string tempValue = rule.DescriptorValue ?? "";
        if (ShowRuleNodeClosestAssignment)
        {
            closestStdDevs = VM_BodyTypeProfileEditor.ComputeStdDevsForAllRules(this);
            closestAllRules = Rules.ToList();
            closestDefaults = GetDefaultValuesByCategory();
        }

        var rows = new List<VM_RuleNodeMatchRow>();
        int added = 0, removed = 0;
        foreach (var key in union
                     .OrderBy(k => k.Gender)
                     .ThenBy(k => k.PresetLabel, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(k => k.Weight))
        {
            bool inCurrent = current.Contains(key);
            bool inOriginal = original.Contains(key);
            RuleMatchDiffState state;
            if (inCurrent && !inOriginal) { state = RuleMatchDiffState.Added; added++; }
            else if (!inCurrent && inOriginal) { state = RuleMatchDiffState.Removed; removed++; }
            else state = RuleMatchDiffState.Unchanged;

            string measurementsDisplay = "";
            if (displayNames.Count > 0)
            {
                if (MeasurementCache.TryGetValue(key, out var entry) && entry?.Measurements != null)
                {
                    var parts = new List<string>(displayNames.Count);
                    foreach (var n in displayNames)
                    {
                        if (entry.Measurements.TryGetValue(n, out var v) && v.HasValue)
                            parts.Add(n + "=" + v.Value.ToString("F2", System.Globalization.CultureInfo.InvariantCulture));
                        else
                            parts.Add(n + "=—");
                    }
                    measurementsDisplay = string.Join("  ", parts);
                }
                else
                {
                    measurementsDisplay = "(no cached measurements for this slice)";
                }
            }

            rows.Add(new VM_RuleNodeMatchRow(
                key.PresetLabel, key.Gender, key.Weight, measurementsDisplay, state)
            {
                ClosestAssignmentDisplay = ShowRuleNodeClosestAssignment
                    ? VM_BodyTypeProfileEditor.BuildClosestAssignmentSuffix(
                        this, tempCategory, tempValue, key, closestStdDevs,
                        closestAllRules, closestDefaults)
                    : "",
            });
        }

        PopulateMatchingPresets(rows);

        string scope = "'" + (rule.DescriptorCategory ?? "") + ":" + (rule.DescriptorValue ?? "") + "'";
        SelectedNodeMatchingStatus = $"Temp edit preview for rule {scope}: {current.Count} conforming "
            + $"(+{added} new, -{removed} dropped).";
    }

    /// <summary>Rebuilds <see cref="RuleNodeSortOptions"/> for the sort dropdown: "Name" first,
    /// then every available measurement, with the metrics referenced (Measurement-kind conditions)
    /// by <paramref name="relevantRules"/> hoisted ahead of the rest so the rule's own metrics are
    /// easiest to reach. Only rewrites the collection when the option set actually changed, so a
    /// per-keystroke refresh doesn't keep collapsing an open dropdown. Repairs an invalid selection
    /// back to "Name" silently (the caller re-populates with the correct sort).</summary>
    private void RefreshRuleNodeSortOptions(IEnumerable<VM_MeasurementRule>? relevantRules)
    {
        var referenced = new List<string>();
        var referencedSet = new HashSet<string>(StringComparer.Ordinal);
        if (relevantRules != null)
        {
            foreach (var rule in relevantRules)
            {
                if (rule?.Groups == null) continue;
                foreach (var g in rule.Groups)
                {
                    if (g?.Conditions == null) continue;
                    foreach (var c in g.Conditions)
                    {
                        if (c == null || c.Kind != MeasurementConditionKind.Measurement) continue;
                        if (string.IsNullOrEmpty(c.MeasurementName)) continue;
                        if (referencedSet.Add(c.MeasurementName)) referenced.Add(c.MeasurementName);
                    }
                }
            }
        }
        referenced.Sort(StringComparer.OrdinalIgnoreCase);

        var others = Measurements
            .Select(m => m?.Name)
            .Where(n => !string.IsNullOrEmpty(n) && !referencedSet.Contains(n!))
            .Select(n => n!)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var options = new List<string>(referenced.Count + others.Count + 1) { RuleNodeSortByName };
        options.AddRange(referenced);
        options.AddRange(others);

        if (options.SequenceEqual(RuleNodeSortOptions, StringComparer.Ordinal)) return;

        // Preserve the chosen sort across the rebuild: clearing the bound collection transiently
        // nulls the ComboBox selection, which would otherwise silently drop a metric sort back to
        // Name. Suppress the resort hook while we swap the list and re-apply the selection (the
        // caller re-populates the rows with the correct sort itself).
        var previousSelection = SelectedRuleNodeSortOption;
        _suppressRuleNodeResort = true;
        RuleNodeSortOptions.Clear();
        foreach (var o in options) RuleNodeSortOptions.Add(o);
        SelectedRuleNodeSortOption = options.Contains(previousSelection, StringComparer.Ordinal)
            ? previousSelection
            : RuleNodeSortByName;
        _suppressRuleNodeResort = false;
    }

    /// <summary>Reconciles <see cref="SelectedNodeMatchingPresets"/> to <paramref name="rows"/>
    /// (sorted by <see cref="SelectedRuleNodeSortOption"/>) <em>non-destructively</em>: when the new
    /// content matches what's already displayed it leaves the collection untouched, so a refresh
    /// triggered by something that didn't change membership (e.g. loading a preset in the viewer)
    /// doesn't reset the ListBox's scroll position or drop its selection. Only when the content
    /// actually differs does it rebuild, restoring the selection by (preset, gender, weight).
    /// <para>"Content" here is every field the row template draws — slice identity, diff state,
    /// measurement readout, and the closest-assignment suffix — so a toggle that only changes
    /// the suffix still repaints.</para></summary>
    private void PopulateMatchingPresets(List<VM_RuleNodeMatchRow> rows)
    {
        var sorted = SortRuleNodeRows(rows).ToList();
        if (MatchingPresetsContentEquals(sorted)) return;

        (string PresetLabel, Gender Gender, int Weight)? prevKey =
            SelectedNodeMatchRow is { } s ? (s.PresetLabel, s.Gender, s.Weight) : null;

        SelectedNodeMatchingPresets.Clear();
        foreach (var r in sorted) SelectedNodeMatchingPresets.Add(r);

        if (prevKey.HasValue)
        {
            SelectedNodeMatchRow = SelectedNodeMatchingPresets.FirstOrDefault(r =>
                string.Equals(r.PresetLabel, prevKey.Value.PresetLabel, StringComparison.Ordinal)
                && r.Gender == prevKey.Value.Gender
                && r.Weight == prevKey.Value.Weight);
        }
    }

    /// <summary>True when <paramref name="candidate"/> (already sorted) has the same rows in the same
    /// order as the currently-displayed <see cref="SelectedNodeMatchingPresets"/>, comparing the
    /// fields that drive the row's display (slice identity, diff state, measurement readout). Lets
    /// <see cref="PopulateMatchingPresets"/> skip a no-op rebuild.</summary>
    private bool MatchingPresetsContentEquals(List<VM_RuleNodeMatchRow> candidate)
    {
        if (candidate.Count != SelectedNodeMatchingPresets.Count) return false;
        for (int i = 0; i < candidate.Count; i++)
        {
            var cur = SelectedNodeMatchingPresets[i];
            var nxt = candidate[i];
            if (cur.Weight != nxt.Weight) return false;
            if (cur.Gender != nxt.Gender) return false;
            if (cur.DiffState != nxt.DiffState) return false;
            if (!string.Equals(cur.PresetLabel, nxt.PresetLabel, StringComparison.Ordinal)) return false;
            if (!string.Equals(cur.MeasurementsDisplay, nxt.MeasurementsDisplay, StringComparison.Ordinal)) return false;
            if (!string.Equals(cur.ClosestAssignmentDisplay, nxt.ClosestAssignmentDisplay, StringComparison.Ordinal)) return false;
        }
        return true;
    }

    /// <summary>Empties the matching-preset list and its selection — used only when there is
    /// genuinely nothing to show (no node selected, no scan cache), never on a transient refresh.</summary>
    private void ClearMatchingPresets()
    {
        if (SelectedNodeMatchingPresets.Count == 0 && SelectedNodeMatchRow == null) return;
        SelectedNodeMatchRow = null;
        SelectedNodeMatchingPresets.Clear();
    }

    /// <summary>Orders matching-preset rows for display. <see cref="RuleNodeSortByName"/> keeps the
    /// (Gender, Preset, Weight) order; a measurement name sorts by that metric's cached value
    /// descending, with slices that have no value for it sinking below the scored ones (then
    /// falling back to the name order for stability).</summary>
    private IEnumerable<VM_RuleNodeMatchRow> SortRuleNodeRows(List<VM_RuleNodeMatchRow> rows)
    {
        var opt = SelectedRuleNodeSortOption;
        if (string.IsNullOrEmpty(opt) || string.Equals(opt, RuleNodeSortByName, StringComparison.Ordinal))
        {
            return rows
                .OrderBy(r => r.Gender)
                .ThenBy(r => r.PresetLabel, StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.Weight);
        }

        return rows
            .Select(r => (row: r, val: GetRowMetricValue(r, opt)))
            .OrderByDescending(t => t.val.HasValue)
            .ThenByDescending(t => t.val ?? 0f)
            .ThenBy(t => t.row.Gender)
            .ThenBy(t => t.row.PresetLabel, StringComparer.OrdinalIgnoreCase)
            .ThenBy(t => t.row.Weight)
            .Select(t => t.row);
    }

    /// <summary>Cached value of <paramref name="metric"/> for the row's (preset, gender, weight)
    /// slice, or null when the slice has no cache entry or no value for that measurement.</summary>
    private float? GetRowMetricValue(VM_RuleNodeMatchRow row, string metric)
    {
        if (row == null || string.IsNullOrEmpty(metric)) return null;
        if (MeasurementCache.TryGetValue((row.PresetLabel, row.Gender, row.Weight), out var entry)
            && entry?.Measurements != null
            && entry.Measurements.TryGetValue(metric, out var v))
        {
            return v;
        }
        return null;
    }

    /// <summary>Re-orders the already-built matching-preset rows after a sort-dropdown change,
    /// without recomputing matches.</summary>
    private void ResortMatchingPresets()
    {
        if (SelectedNodeMatchingPresets.Count == 0) return;
        PopulateMatchingPresets(SelectedNodeMatchingPresets.ToList());
    }

    private bool CanAddDescriptor()
    {
        var cat = NewCategoryInput?.Trim();
        var val = NewValueInput?.Trim();
        return !string.IsNullOrEmpty(cat) && !string.IsNullOrEmpty(val);
    }

    private void AddDescriptorFromInputs()
    {
        var cat = NewCategoryInput?.Trim() ?? "";
        var val = NewValueInput?.Trim() ?? "";
        if (string.IsNullOrEmpty(cat) || string.IsNullOrEmpty(val)) return;

        // Bail if (cat, val) already exists; otherwise we'd add a duplicate that confuses the
        // tree's per-pair count tracking.
        foreach (var d in _parent.AvailableDescriptors)
        {
            if (d == null) continue;
            if (string.Equals(d.Category, cat, StringComparison.Ordinal)
                && string.Equals(d.Value, val, StringComparison.Ordinal))
            {
                return;
            }
        }

        _parent.AvailableDescriptors.Add(new BodyShapeDescriptor.LabelSignature { Category = cat, Value = val });
        // CollectionChanged on AvailableDescriptors triggers RebuildRuleTree automatically.
        NewCategoryInput = "";
        NewValueInput = "";
    }

    private bool CanDeleteSelectedTreeNode()
    {
        // Block delete if any existing rule still produces a descriptor under the node — the
        // user would silently orphan those rules. They can move the rule's Descriptor to a
        // different (Cat, Val) first, then retry the delete.
        switch (SelectedRuleTreeNode)
        {
            case VM_RuleTreeValueNode v:
                foreach (var r in Rules)
                {
                    if (r == null) continue;
                    if (string.Equals(r.DescriptorCategory, v.Category, StringComparison.Ordinal)
                        && string.Equals(r.DescriptorValue, v.Value, StringComparison.Ordinal))
                    {
                        return false;
                    }
                }
                return true;
            case VM_RuleTreeCategoryNode c:
                foreach (var r in Rules)
                {
                    if (r == null) continue;
                    if (string.Equals(r.DescriptorCategory, c.Category, StringComparison.Ordinal))
                    {
                        return false;
                    }
                }
                return true;
            default:
                return false;
        }
    }

    private void DeleteSelectedTreeNode()
    {
        switch (SelectedRuleTreeNode)
        {
            case VM_RuleTreeValueNode v:
                RemoveDescriptor(v.Category, v.Value);
                break;
            case VM_RuleTreeCategoryNode c:
                // Remove every Value under this Category. Iterate via snapshot so the
                // CollectionChanged callback doesn't trip the foreach.
                var pairs = new List<(string Cat, string Val)>();
                foreach (var d in _parent.AvailableDescriptors)
                {
                    if (d != null
                        && string.Equals(d.Category, c.Category, StringComparison.Ordinal)
                        && !string.IsNullOrEmpty(d.Value))
                    {
                        pairs.Add((d.Category, d.Value));
                    }
                }
                foreach (var (cat, val) in pairs) RemoveDescriptor(cat, val);
                break;
        }
    }

    private void RemoveDescriptor(string category, string value)
    {
        for (int i = _parent.AvailableDescriptors.Count - 1; i >= 0; i--)
        {
            var d = _parent.AvailableDescriptors[i];
            if (d == null) continue;
            if (string.Equals(d.Category, category, StringComparison.Ordinal)
                && string.Equals(d.Value, value, StringComparison.Ordinal))
            {
                _parent.AvailableDescriptors.RemoveAt(i);
            }
        }

        // If the deleted Value was its Category's default, clear it so no dangling default
        // lingers in the map after the catalog entry is gone. Clearing also re-shows the
        // "Make Default" checkbox on any surviving sibling (RefreshDefaultStateForCategory runs
        // against the rebuilt tree). Catalog removal already triggers RebuildRuleTree via
        // AvailableDescriptors.CollectionChanged, so the node set is current by the time this runs.
        if (string.Equals(GetDefaultValueForCategory(category), value, StringComparison.Ordinal))
        {
            SetDefaultValueForCategory(category, "");
        }
    }

    /// <summary>Re-derives one cache entry's descriptor list by running the profile's
    /// current rules against its cached measurements. Cheap: rule evaluation only, no
    /// mesh work. Mirrors the rule-loop in <see cref="BodySlideMeasurementEvaluator.Evaluate"/>
    /// so re-deriving from cache produces the same descriptors as a fresh evaluation —
    /// including the external-descriptor seed and slider values: the key's preset is resolved from
    /// the BodySlides menu, its stored Manual annotations seed the pass and its slider values feed
    /// Slider conditions at the key's weight, exactly like at scan time. <paramref name="seedContext"/> lets bulk
    /// callers (RebuildScanResultsFromCache, ComputeRuleMatchSet) pay the context assembly once;
    /// null = assemble it per call.</summary>
    public List<BodyShapeDescriptor.LabelSignature> DeriveDescriptorsFor(
        (string PresetLabel, Gender Gender, int Weight) key,
        BodyTypeProfile profileModel,
        bool includeDrafts,
        ExternalDescriptorSeedContext? seedContext = null)
        => DeriveDescriptorsFor(key, profileModel, includeDrafts, seedContext, out _);

    /// <summary>As <see cref="DeriveDescriptorsFor(ValueTuple{string, Gender, int}, BodyTypeProfile, bool, ExternalDescriptorSeedContext?)"/>,
    /// also returning the external seed the pass ran with, so
    /// <see cref="RebuildScanResultsFromCache"/> can keep it for the Match Presets list without
    /// deriving the slider labels twice.</summary>
    private List<BodyShapeDescriptor.LabelSignature> DeriveDescriptorsFor(
        (string PresetLabel, Gender Gender, int Weight) key,
        BodyTypeProfile profileModel,
        bool includeDrafts,
        ExternalDescriptorSeedContext? seedContext,
        out HashSet<(string Category, string Value)> externals,
        bool includeStoredAnnotations = true)
    {
        var result = new List<BodyShapeDescriptor.LabelSignature>();
        externals = new HashSet<(string Category, string Value)>();
        if (!MeasurementCache.TryGetValue(key, out var entry)) return result;
        if (profileModel == null) return result;

        // RuleMatches expects float values, not float?. A null cache entry means the
        // evaluator failed to compute that measurement, so any rule depending on it
        // should fail to match — which is what dropping the key from the dict yields.
        var floats = new Dictionary<string, float>(entry.Measurements.Count, StringComparer.Ordinal);
        foreach (var kv in entry.Measurements)
            if (kv.Value.HasValue) floats[kv.Key] = kv.Value.Value;

        // Shared classifier pass — identical semantics to BodySlideMeasurementEvaluator.Evaluate
        // (filter eligible by gender/draft/valid descriptor, dependency-order so aggregators see the
        // matched set, materialize each Category's default as it resolves so aggregators referencing
        // a default value fire). Gender is taken from the cache key — every cached entry was scanned
        // with a known (PresetLabel, Gender, Weight) coordinate.
        var eligible = BodySlideMeasurementEvaluator.FilterEligibleRules(profileModel.Rules, key.Gender, includeDrafts);
        seedContext ??= _parent?.BuildExternalDescriptorSeedContext();
        externals = GetExternalDescriptorsFor(key, seedContext, includeStoredAnnotations);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var defaults = BodySlideMeasurementEvaluator.RunClassifierRules(
            eligible, floats, profileModel.DefaultDescriptorValuesByCategory,
            (rule, _) =>
            {
                string k = rule.Descriptor.Category + "::" + rule.Descriptor.Value;
                if (seen.Add(k))
                    result.Add(new BodyShapeDescriptor.LabelSignature
                    {
                        Category = rule.Descriptor.Category,
                        Value = rule.Descriptor.Value,
                    });
            },
            externals,
            seedContext?.SliderSampleFor(key));

        // Default pass: emit each Category's default for any Category that produced no rule
        // descriptor on this slice, so the editor's cached Match-Presets display agrees with a
        // fresh evaluation.
        foreach (var def in defaults)
        {
            string k = def.Category + "::" + def.Value;
            if (!seen.Add(k)) continue;
            result.Add(new BodyShapeDescriptor.LabelSignature { Category = def.Category, Value = def.Value });
        }
        return result;
    }

    /// <summary>Rebuilds <see cref="ScanResults"/> from the measurements cache + the
    /// profile's current rules. O(presets × rules) and pure CPU — no mesh work, no GL,
    /// no viewer needed. Called after a scan and on profile bind so the Match Presets
    /// display reflects whatever's in the cache without forcing another scan.
    /// <para>Side effect: clears <see cref="ScanResultsStale"/>. The function's whole job
    /// is "re-derive descriptors against the current rules"; once it runs to completion
    /// the descriptor list is by definition not stale relative to the cache + rules state
    /// observed at call time. This is what lets callers (profile-select hydrate, scan
    /// completion, Label-Then-Suggest table populate, etc.) avoid each remembering to
    /// reset the flag manually — and is the right place to recover from
    /// <c>ScanResultsStale</c>'s default-<c>true</c> initializer after a fresh profile
    /// deserialization. Subsequent rule / measurement / KV edits flip the flag back via
    /// <see cref="MarkScanResultsStale"/>.</para></summary>
    public void RebuildScanResultsFromCache(BodyTypeProfile profileModel, bool includeDrafts = true)
    {
        ScanResults.Clear();
        SeedDescriptors.Clear();
        // Seed context assembled once for the whole rebuild (VM dumps + preset sweep), not per
        // cache key — it feeds each key's external-descriptor seed (live slider labels +
        // stored manual/library annotations).
        var seedContext = _parent?.BuildExternalDescriptorSeedContext();
        foreach (var key in MeasurementCache.Keys)
        {
            ScanResults[key] = DeriveDescriptorsFor(key, profileModel, includeDrafts, seedContext, out var externals);
            if (externals.Count > 0) SeedDescriptors[key] = externals;
        }
        ScanResultsStale = false;
        // The descriptors now reflect the current rules; snapshot that rule state so a later
        // rule edit can tell a real change from an edit-then-revert (RevalidateRulesStale).
        CaptureRuleBaseline();
    }

    /// <summary>External-descriptor seed for one cache key: the key's preset is resolved via the
    /// context's lookup, its slider labels derived live from the context's classification rules at
    /// the key's weight, plus its stored Manual / Library annotations. Empty when the preset can't
    /// be resolved (deleted preset, menu unavailable) or the context is null (no editor parent —
    /// derive then behaves exactly as before seeding existed).</summary>
    private static HashSet<(string Category, string Value)> GetExternalDescriptorsFor(
        (string PresetLabel, Gender Gender, int Weight) key,
        ExternalDescriptorSeedContext? seedContext,
        bool includeStoredAnnotations = true)
    {
        if (seedContext == null) return new HashSet<(string Category, string Value)>();
        return seedContext.PresetModelLookup.TryGetValue((key.PresetLabel, key.Gender), out var presetModel)
            ? BodySlideMeasurementEvaluator.CollectExternalDescriptors(presetModel, key.Weight, includeStoredAnnotations)
            : new HashSet<(string Category, string Value)>();
    }

    /// <summary>Every descriptor one slice carries <b>by rules alone</b>: this profile's classifier
    /// output, with the preset's stored Manual annotations left out of both the seed and the result. Without them a Category's default is no longer
    /// suppressed by a hand label, and aggregator rules see only rule-derived descriptors -- so this is
    /// what the rules say, independent of any contradicting annotation. Used by Show Spread's
    /// "Ignore Manual Annotations" mode; pass one <paramref name="seedContext"/> for a whole batch.</summary>
    internal HashSet<(string Category, string Value)> DeriveRuleOnlyDescriptors(
        (string PresetLabel, Gender Gender, int Weight) key,
        BodyTypeProfile profileModel,
        ExternalDescriptorSeedContext? seedContext)
    {
        var derived = DeriveDescriptorsFor(key, profileModel, includeDrafts: true, seedContext,
            out var ruleExternals, includeStoredAnnotations: false);
        var result = new HashSet<(string Category, string Value)>(ruleExternals);
        foreach (var d in derived) result.Add((d.Category, d.Value));
        return result;
    }
}

/// <summary>Per-row diagnostic for whether a <see cref="VM_NamedKeyVertex"/> can be
/// resolved against the currently-loaded mesh in <see cref="VM_BodyTypeProfile.ActiveViewer"/>.
/// Driven by <see cref="VM_BodyTypeProfile.RefreshMeasurementValues"/>; never persisted.
/// Surfaces in the KV grid as a small badge and feeds the top-level unresolved-KV banner.</summary>
public enum KeyVertexResolutionState
{
    /// <summary>No active viewer yet, or no evaluation has run. Treated as "not yet a problem" by the UI.</summary>
    Unknown = 0,
    /// <summary>ShapeName matched a loaded mesh and VertexIndex is in range — overlays will render.</summary>
    Resolved = 1,
    /// <summary>No loaded mesh has a shape with this <see cref="VM_NamedKeyVertex.ShapeName"/>.
    /// Almost always means the profile was authored against a different body (e.g. duplicated
    /// from CBBE then used against 3BA before Capture-from-Active-Viewer remapped names).</summary>
    ShapeNotLoaded = 2,
    /// <summary>ShapeName matched but <see cref="VM_NamedKeyVertex.VertexIndex"/> &gt;= mesh vertex count.</summary>
    IndexOutOfRange = 3,
    /// <summary>Capture-from-Active-Viewer rewrote this Explicit-strategy KV's ShapeName onto a
    /// new body. The old VertexIndex is no longer trustworthy — the user must re-pick on the
    /// new mesh before evaluation can use it. BoundingBox-strategy KVs self-heal and never
    /// receive this state.</summary>
    NeedsRepick = 4,
}

/// <summary>Per-row diagnostic for whether a <see cref="VM_NamedRegion"/>'s box resolves to a
/// valid (watertight, expected-cap-count) region against the currently-loaded mesh. Driven by
/// <see cref="VM_BodyTypeProfile.RecomputeRegionResolutionStates"/>; never persisted. Surfaces in
/// the regions grid as a badge + diagnostic tooltip and feeds the top-level unresolved banner.</summary>
public enum RegionResolutionState
{
    /// <summary>No active viewer yet, or no resolve has run. Treated as "not yet a problem" by the UI.</summary>
    Unknown = 0,
    /// <summary>The box resolved to a valid watertight region with the expected cap-loop count.</summary>
    Resolved = 1,
    /// <summary>No loaded mesh has a shape with this <see cref="VM_NamedRegion.ShapeName"/> (or it has no geometry).</summary>
    ShapeNotLoaded = 2,
    /// <summary>The box intersects the mesh but failed validation (not watertight, wrong cap-loop
    /// count, multiple disconnected pieces, or degenerate). The specific reason is in
    /// <see cref="VM_NamedRegion.ResolveDiagnostic"/>.</summary>
    Invalid = 3,
}

/// <summary>How the selected region is drawn in the viewer (a viewing preference, not persisted).</summary>
public enum RegionViewModeKind
{
    /// <summary>Show only the cyan cut contour (the cap loop[s]). The default.</summary>
    EndCap = 0,
    /// <summary>Draw the whole region as a magenta filled solid (visible through the body from any
    /// angle), with cyan vertices + cut edges on top.</summary>
    Solid = 1,
}

/// <summary>Row VM for a single <see cref="NamedRegion"/> (the box input to a
/// <see cref="MeasurementKind.RegionVolume"/> measurement). Mirrors <see cref="VM_NamedKeyVertex"/>:
/// observable box fields, a <see cref="DeleteCommand"/>, and a <see cref="DumpToModel"/>; a region
/// has no criterion (unlike a key vertex) but carries an optional <see cref="ExpectedCapCount"/>.</summary>
public class VM_NamedRegion : VM
{
    private readonly VM_BodyTypeProfile _parent;

    public VM_NamedRegion(NamedRegion source, VM_BodyTypeProfile parent)
    {
        _parent = parent;
        Name = source.Name ?? "";
        ShapeName = source.ShapeName ?? "";
        BoxMinX = source.BoxMinX;
        BoxMinY = source.BoxMinY;
        BoxMinZ = source.BoxMinZ;
        BoxMaxX = source.BoxMaxX;
        BoxMaxY = source.BoxMaxY;
        BoxMaxZ = source.BoxMaxZ;
        RotX = source.RotX;
        RotY = source.RotY;
        RotZ = source.RotZ;
        ExpectedCapCount = source.ExpectedCapCount;
        CapMode = source.CapMode;
        DefiningPresetLabel = source.DefiningPresetLabel ?? "";
        DefiningWeight = source.DefiningWeight;
        // Deep-copy the curated vertex edits so the row VM owns its own mutable list (the geometry the
        // model holds and the geometry the grid edits must not alias).
        if (source.VertexEdits != null)
            foreach (var e in source.VertexEdits)
                if (e != null)
                    VertexEdits.Add(new RegionVertexEdit { X = e.X, Y = e.Y, Z = e.Z, Additive = e.Additive, IndexHint = e.IndexHint });
        EditedVertexCount = VertexEdits.Count;

        DeleteCommand = new RelayCommand(
            canExecute: _ => true,
            execute: _ => _parent.Regions.Remove(this));

        // Reverts the region to a plain box (drops every curated vertex edit). No-ops when there are none.
        ClearEditsCommand = new RelayCommand(
            canExecute: _ => true,
            execute: _ => _parent.ClearRegionVertexEdits(this));
    }

    public string Name { get; set; }
    public string ShapeName { get; set; }
    public float BoxMinX { get; set; }
    public float BoxMinY { get; set; }
    public float BoxMinZ { get; set; }
    public float BoxMaxX { get; set; }
    public float BoxMaxY { get; set; }
    public float BoxMaxZ { get; set; }

    /// <summary>Box rotation about its center, Euler degrees (X then Y then Z). 0/0/0 = axis-aligned.
    /// Editable in the grid; lets the cut plane align with a tilted feature.</summary>
    public float RotX { get; set; }
    public float RotY { get; set; }
    public float RotZ { get; set; }

    /// <summary>Expected cap-loop count (1 = chest bump, 2 = limb segment). Null = accept any valid
    /// count. Persisted; surfaced as an editable numeric in the grid.</summary>
    public int? ExpectedCapCount { get; set; }

    /// <summary>How the loop(s) are capped — FlatPlane (salami cut: tissue past a flat plane) or
    /// AnatomicalFan (enclosed by the deformed ring). Changes what the volume means; surfaced as a
    /// grid combo. Defaults to FlatPlane.</summary>
    public RegionVolumeEvaluator.RegionCapMode CapMode { get; set; } = RegionVolumeEvaluator.RegionCapMode.FlatPlane;

    /// <summary>Combo options for the CapMode column.</summary>
    public static System.Array CapModeOptions { get; } = System.Enum.GetValues(typeof(RegionVolumeEvaluator.RegionCapMode));

    /// <summary>Hand-curated add/remove vertex edits (Option B), in zeroed space. Mutated by the
    /// editor's vertex-edit pick handler; mirrored to/from the model. Non-empty switches the region's
    /// resolve onto the vertex-granular induced path. Bulk-managed (not per-field bound), so the row
    /// surfaces <see cref="EditedVertexCount"/> for its badge rather than the list itself.</summary>
    public List<RegionVertexEdit> VertexEdits { get; set; } = new();

    /// <summary>Count of <see cref="VertexEdits"/>, surfaced for the grid's "edited" badge. Set whenever
    /// the list changes (Fody raises the notification so the badge updates live).</summary>
    public int EditedVertexCount { get; set; }

    /// <summary>True when this region carries any curated vertex edit (drives the row badge visibility).</summary>
    public bool HasVertexEdits => EditedVertexCount > 0;

    /// <summary>Recordkeeping (read-only in the grid): the preset + weight the box was authored
    /// against. The box is stored in sliders-0 space; these just let the user reload that context.</summary>
    public string DefiningPresetLabel { get; set; } = "";
    public int DefiningWeight { get; set; } = -1;

    /// <summary>Display string for the defining-preset grid column: "<i>label</i> @ W<i>weight</i>",
    /// or "—" when unset.</summary>
    public string DefiningPresetDisplay =>
        string.IsNullOrEmpty(DefiningPresetLabel)
            ? "—"
            : (DefiningWeight >= 0 ? $"{DefiningPresetLabel} @ W{DefiningWeight}" : DefiningPresetLabel);

    /// <summary>True when at least one other row in <see cref="VM_BodyTypeProfile.Regions"/> shares
    /// this <see cref="Name"/> (Ordinal, trimmed). Driven by
    /// <see cref="VM_BodyTypeProfile.RecomputeDuplicateRegionNames"/>; the row never computes it itself.</summary>
    public bool HasDuplicateName { get; set; }

    /// <summary>Resolution diagnostic against the active mesh. Recomputed by
    /// <see cref="VM_BodyTypeProfile.RecomputeRegionResolutionStates"/>; never written by the row.</summary>
    public RegionResolutionState ResolutionState { get; set; } = RegionResolutionState.Unknown;

    /// <summary>Human-readable detail for the current <see cref="ResolutionState"/>: the rejection
    /// reason when Invalid, or a "N cap loop(s), volume V" summary when Resolved. Empty when Unknown.
    /// Shown as the status-badge tooltip.</summary>
    public string ResolveDiagnostic { get; set; } = "";

    public RelayCommand DeleteCommand { get; }

    /// <summary>Drops every curated vertex edit, reverting the region to its plain box. Bound to the
    /// "Clear edits" affordance in the Regions grid.</summary>
    public RelayCommand ClearEditsCommand { get; }

    public NamedRegion DumpToModel() => new()
    {
        Name = Name?.Trim() ?? "",
        ShapeName = ShapeName?.Trim() ?? "",
        BoxMinX = BoxMinX,
        BoxMinY = BoxMinY,
        BoxMinZ = BoxMinZ,
        BoxMaxX = BoxMaxX,
        BoxMaxY = BoxMaxY,
        BoxMaxZ = BoxMaxZ,
        RotX = RotX,
        RotY = RotY,
        RotZ = RotZ,
        ExpectedCapCount = ExpectedCapCount,
        CapMode = CapMode,
        DefiningPresetLabel = DefiningPresetLabel ?? "",
        DefiningWeight = DefiningWeight,
        VertexEdits = VertexEdits == null
            ? new List<RegionVertexEdit>()
            : VertexEdits.Where(e => e != null)
                .Select(e => new RegionVertexEdit { X = e.X, Y = e.Y, Z = e.Z, Additive = e.Additive, IndexHint = e.IndexHint })
                .ToList(),
    };
}

/// <summary>Row VM for a single <see cref="NamedKeyVertex"/>.</summary>
public class VM_NamedKeyVertex : VM
{
    private readonly VM_BodyTypeProfile _parent;

    public VM_NamedKeyVertex(NamedKeyVertex source, VM_BodyTypeProfile parent)
    {
        _parent = parent;
        Name = source.Name ?? "";
        ShapeName = source.ShapeName ?? "";
        VertexIndex = source.VertexIndex;
        Strategy = source.Strategy;
        BoxMinX = source.BoxMinX;
        BoxMinY = source.BoxMinY;
        BoxMinZ = source.BoxMinZ;
        BoxMaxX = source.BoxMaxX;
        BoxMaxY = source.BoxMaxY;
        BoxMaxZ = source.BoxMaxZ;
        Criterion = source.Criterion;
        RegionRefName = source.RegionRefName ?? "";
        CoordX = source.CoordX;
        CoordY = source.CoordY;
        CoordZ = source.CoordZ;

        DeleteCommand = new RelayCommand(
            canExecute: _ => true,
            execute: _ => _parent.KeyVertices.Remove(this));
    }

    public string Name { get; set; }
    public string ShapeName { get; set; }
    public int VertexIndex { get; set; }
    public KeyVertexStrategy Strategy { get; set; }
    public float BoxMinX { get; set; }
    public float BoxMinY { get; set; }
    public float BoxMinZ { get; set; }
    public float BoxMaxX { get; set; }
    public float BoxMaxY { get; set; }
    public float BoxMaxZ { get; set; }
    public BoundingBoxCriterion Criterion { get; set; }

    /// <summary>Name of the region whose member vertices form the candidate set. Only meaningful when
    /// <see cref="Strategy"/> = <see cref="KeyVertexStrategy.Region"/>; bound to the region dropdown that
    /// replaces the box cell for Region rows.</summary>
    public string RegionRefName { get; set; } = "";

    /// <summary>Region names available to the Region-strategy dropdown, sourced from the parent profile's
    /// Regions tab (the same list the RegionVolume measurement dropdown uses).</summary>
    public IEnumerable<string> AvailableRegionNames => _parent.AvailableRegionNames;

    /// <summary>The picked vertex's zeroed-space (sliders-0, weight-0) position. Only meaningful when
    /// <see cref="Strategy"/> = <see cref="KeyVertexStrategy.Coordinate"/>; captured at pick time (or when
    /// a row is converted to Coordinate) and matched to the nearest current zeroed vertex at evaluation.</summary>
    public float CoordX { get; set; }
    public float CoordY { get; set; }
    public float CoordZ { get; set; }

    /// <summary>Read-only label for the Coordinate row's stored anchor, shown in the "Box / Region / Coord"
    /// grid cell. Recomputed by Fody whenever any of <see cref="CoordX"/>/<see cref="CoordY"/>/<see cref="CoordZ"/>
    /// changes.</summary>
    public string CoordDisplay => $"({CoordX:0.##}, {CoordY:0.##}, {CoordZ:0.##})";

    /// <summary>True when at least one other row in the parent profile's <see cref="VM_BodyTypeProfile.KeyVertices"/>
    /// collection has the same <see cref="Name"/> (Ordinal, trimmed). Driven by
    /// <see cref="VM_BodyTypeProfile.RecomputeDuplicateKeyVertexNames"/>; the row VM never
    /// computes this itself. Surfaces in the editor as a red highlight on the Name cell.</summary>
    public bool HasDuplicateName { get; set; }

    /// <summary>Whether this KV can be resolved on the active mesh. See
    /// <see cref="KeyVertexResolutionState"/> for the states. Recomputed by
    /// <see cref="VM_BodyTypeProfile.RefreshMeasurementValues"/>; never written by the row VM.</summary>
    public KeyVertexResolutionState ResolutionState { get; set; } = KeyVertexResolutionState.Unknown;

    /// <summary>Transient (non-persisted) sticky flag set by Capture-from-Active-Viewer when
    /// it rewrote this Explicit-strategy KV's ShapeName onto a new body. The stored VertexIndex
    /// almost certainly points at unrelated anatomy on the new topology, so we keep the warning
    /// visible until the user either re-picks (which clears via the VertexIndex change handler)
    /// or switches Strategy to BoundingBox (which clears via the Strategy change handler).</summary>
    public bool NeedsRepick { get; set; }

    public RelayCommand DeleteCommand { get; }

    public NamedKeyVertex DumpToModel() => new()
    {
        Name = Name?.Trim() ?? "",
        ShapeName = ShapeName?.Trim() ?? "",
        VertexIndex = VertexIndex,
        Strategy = Strategy,
        BoxMinX = BoxMinX,
        BoxMinY = BoxMinY,
        BoxMinZ = BoxMinZ,
        BoxMaxX = BoxMaxX,
        BoxMaxY = BoxMaxY,
        BoxMaxZ = BoxMaxZ,
        Criterion = Criterion,
        RegionRefName = RegionRefName?.Trim() ?? "",
        CoordX = CoordX,
        CoordY = CoordY,
        CoordZ = CoordZ,
    };
}

/// <summary>Row VM for a single <see cref="MeasurementDefinition"/>. Tracks the live readout value.</summary>
public class VM_MeasurementDefinition : VM
{
    private readonly VM_BodyTypeProfile _parent;

    /// <summary>Last committed <see cref="Name"/>, tracked so a rename can be detected (the Fody
    /// <c>OnNameChanged()</c> hook is parameterless, so we keep the prior value ourselves). Seeded
    /// to "" so the load-time Name set is treated as "no prior name" and skips cache migration.</summary>
    private string _previousName = "";

    public VM_MeasurementDefinition(MeasurementDefinition source, VM_BodyTypeProfile parent)
    {
        _parent = parent;
        Name = source.Name ?? "";
        Kind = source.Kind;
        Axis = source.Axis;
        NumeratorAxis = source.NumeratorAxis;
        DenominatorAxis = source.DenominatorAxis;
        AngleViewAxis = source.AngleViewAxis;

        var refs = source.VertexRefNames ?? new List<string>();
        VertexRefA = refs.Count > 0 ? refs[0] : "";
        VertexRefB = refs.Count > 1 ? refs[1] : "";
        VertexRefC = refs.Count > 2 ? refs[2] : "";
        VertexRefD = refs.Count > 3 ? refs[3] : "";
        RegionRefName = source.RegionRefName ?? "";
        GirthAggregate = source.GirthAggregate;
        GirthStep = source.GirthStep;
        TraceMetric = source.TraceMetric;
        ProfileMetric = source.ProfileMetric;
        var ops = source.MeasurementRefNames ?? new List<string>();
        MeasurementRefA = ops.Count > 0 ? ops[0] ?? "" : "";
        MeasurementRefB = ops.Count > 1 ? ops[1] ?? "" : "";
        Enabled = source.Enabled;

        DeleteCommand = new RelayCommand(
            canExecute: _ => true,
            execute: _ => _parent.Measurements.Remove(this));

        // Opens a separate window plotting this measurement's distribution across every
        // (preset, weight) entry in the profile's MeasurementCache. The execute path is
        // fire-and-forget so the WPF dispatcher returns immediately; the actual await on
        // a possibly-running scan happens inside the profile method. canExecute requires
        // a non-empty Name (the cache is keyed by name, so an empty name has no data).
        OpenHistogramCommand = new RelayCommand(
            canExecute: _ => !string.IsNullOrEmpty(Name),
            execute: _ => _ = _parent.OpenMeasurementHistogramAsync(this));
    }

    public string Name { get; set; }

    /// <summary>Fody-invoked on every <see cref="Name"/> change, including the load-time set. When
    /// this is a genuine rename (a non-empty prior name → a non-empty new name) it migrates the
    /// cached values to the new key rather than letting the next scan recompute them — see
    /// <see cref="VM_BodyTypeProfile.RenameMeasurementInCache"/>. The numeric value depends only on
    /// the measurement's geometry (Kind/Axis/VertexRefs/KVs), never its name, so reusing the value
    /// under the new name is exact.</summary>
    private void OnNameChanged()
    {
        var before = _previousName;
        var after = Name;
        _previousName = after;
        _parent?.RenameMeasurementInCache(before, after, this);
        _parent?.RenameMeasurementInRules(before, after);
    }

    public MeasurementKind Kind { get; set; }
    public MeasurementAxis Axis { get; set; }

    /// <summary>How to reduce the numerator pair for a <see cref="MeasurementKind.RatioDistance"/> entry.
    /// Null = full 3D length (legacy). Ignored for non-ratio kinds.</summary>
    public MeasurementAxis? NumeratorAxis { get; set; }

    /// <summary>How to reduce the denominator pair for a <see cref="MeasurementKind.RatioDistance"/> entry.
    /// Null = full 3D length (legacy). Ignored for non-ratio kinds.</summary>
    public MeasurementAxis? DenominatorAxis { get; set; }

    /// <summary>For a <see cref="MeasurementKind.Angle"/> entry, the axis the angle is viewed along
    /// (both lines projected onto the plane perpendicular to it). Null = full 3D. Ignored for other kinds.</summary>
    public MeasurementAxis? AngleViewAxis { get; set; }

    public string VertexRefA { get; set; }
    public string VertexRefB { get; set; }
    public string VertexRefC { get; set; }
    public string VertexRefD { get; set; }

    /// <summary>For a <see cref="MeasurementKind.RegionVolume"/> or <see cref="MeasurementKind.Girth"/>
    /// measurement, the name of the <see cref="VM_NamedRegion"/> whose box volume (or band) this measures.
    /// Empty/ignored for all other kinds (which read <see cref="VertexRefA"/>..D instead).</summary>
    public string RegionRefName { get; set; } = "";

    /// <summary>For a <see cref="MeasurementKind.Girth"/> measurement, how its slices reduce to one value.</summary>
    public GirthAggregate GirthAggregate { get; set; } = GirthAggregate.Max;

    /// <summary>For a <see cref="MeasurementKind.Girth"/> measurement, the slice spacing. Not shown in the grid;
    /// carried through so a hand-edited value survives a save.</summary>
    public float GirthStep { get; set; } = 1.0f;

    /// <summary>For a <see cref="MeasurementKind.TorsoTrace"/> measurement, what is read from the torso trace.</summary>
    public TorsoTraceMetric TraceMetric { get; set; } = TorsoTraceMetric.StemWindowFlare;

    /// <summary>For a <see cref="MeasurementKind.MidlineProfile"/> measurement, what is read from the centre-line
    /// front contour.</summary>
    public MidlineProfileMetric ProfileMetric { get; set; } = MidlineProfileMetric.LowerBellyBulge;

    /// <summary>For a <see cref="MeasurementKind.MeasurementRatio"/> measurement, the numerator (A) and
    /// denominator (B) measurement names. Shown in the A / B cells in place of the key-vertex pickers.
    /// Empty/ignored for all other kinds.</summary>
    public string MeasurementRefA { get; set; } = "";
    public string MeasurementRefB { get; set; } = "";

    /// <summary>False when <see cref="MeasurementRefA"/> / <see cref="MeasurementRefB"/> is non-empty but names no
    /// other measurement in the profile (or names this row). Set by
    /// <see cref="VM_BodyTypeProfile.RecomputeMeasurementRefValidity"/>; true for non-ratio kinds.</summary>
    public bool IsMeasRefAValid { get; set; } = true;
    public bool IsMeasRefBValid { get; set; } = true;

    /// <summary>Latest evaluated value against the active viewer; null when no viewer or evaluation failed.</summary>
    public float? LiveValue { get; set; }

    /// <summary>Bound to the Enabled checkbox in the Measurements grid. False keeps the definition but stops it
    /// being scanned or cached (see <see cref="MeasurementDefinition.Enabled"/>). The Live column still evaluates
    /// it against the previewed preset, which costs no disk space and helps when revisiting the measurement.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>True when at least one other row in the parent profile's <see cref="VM_BodyTypeProfile.Measurements"/>
    /// collection has the same <see cref="Name"/> (Ordinal, trimmed). Driven by
    /// <see cref="VM_BodyTypeProfile.RecomputeDuplicateMeasurementNames"/>. Surfaces in the
    /// editor as a red highlight on the Name cell.</summary>
    public bool HasDuplicateName { get; set; }

    /// <summary>True when this row's <see cref="VertexRefA"/> (etc.) names an existing
    /// <see cref="VM_NamedKeyVertex"/> in the parent profile, or is empty. False when the
    /// reference is a non-empty string that doesn't match any current key vertex — typically
    /// because the user deleted the referenced KV or typed a stale name. Set by
    /// <see cref="VM_BodyTypeProfile.RecomputeMeasurementRefValidity"/>; defaults to true so
    /// fresh / loading rows don't briefly flash red before the first recompute. Surfaces in
    /// the Measurements grid as a per-cell red wash on the invalid ref column. Cells C and D
    /// only flag invalid when <see cref="ShowRefC"/> / <see cref="ShowRefD"/> is true — for other kinds the
    /// fields are inert, so a stale value there doesn't represent a broken evaluation.</summary>
    public bool IsRefAValid { get; set; } = true;
    public bool IsRefBValid { get; set; } = true;
    public bool IsRefCValid { get; set; } = true;
    public bool IsRefDValid { get; set; } = true;

    public RelayCommand DeleteCommand { get; }

    /// <summary>Per-row command that opens a <see cref="Window_MeasurementHistogram"/>
    /// showing the distribution of this measurement's cached values across the profile's
    /// (preset, weight) entries. Drives a scan via the parent profile/editor first when
    /// the cache is stale, mirroring the gating used elsewhere for cache-dependent reads.</summary>
    public RelayCommand OpenHistogramCommand { get; }

    public IEnumerable<string> AvailableKeyVertexNames => _parent.AvailableKeyVertexNames;

    /// <summary>Region names available to a RegionVolume measurement's region dropdown.</summary>
    public IEnumerable<string> AvailableRegionNames => _parent.AvailableRegionNames;

    /// <summary>Measurement names available to a MeasurementRatio's operand dropdowns (every other row).</summary>
    public IEnumerable<string> AvailableMeasurementNames =>
        _parent.AvailableMeasurementNames.Where(n => !string.Equals(n, Name?.Trim(), StringComparison.Ordinal));

    /// <summary>Re-raises the cross-object <see cref="AvailableMeasurementNames"/> list after a measurement is
    /// added, removed or renamed (Fody can't see that dependency).</summary>
    internal void NotifyAvailableMeasurementNamesChanged() => ManuallyRaisePropertyChanged(nameof(AvailableMeasurementNames));

    public bool ShowAxisField => Kind == MeasurementKind.AxisDistance
                              || Kind == MeasurementKind.SignedAxisDistance
                              || Kind == MeasurementKind.SignedPointDistance;
    /// <summary>True for the 4-ref kinds (RatioDistance, Angle): the C and D columns are live.</summary>
    public bool ShowSecondPair => Kind == MeasurementKind.RatioDistance || Kind == MeasurementKind.Angle;

    /// <summary>True when the C column is live: the 4-ref kinds, and TorsoTrace (its third sternum point).</summary>
    public bool ShowRefC => ShowSecondPair || Kind == MeasurementKind.TorsoTrace;

    /// <summary>True when the D column is live: the 4-ref kinds, and TorsoTrace (its widest-chest point).</summary>
    public bool ShowRefD => ShowSecondPair || Kind == MeasurementKind.TorsoTrace;

    /// <summary>True for RatioDistance only: the Num Axis / Den Axis columns are live.</summary>
    public bool ShowRatioAxisFields => Kind == MeasurementKind.RatioDistance;

    /// <summary>True for Angle: the Axis cell shows the View picker (<see cref="AngleViewAxis"/>)
    /// instead of the distance axis.</summary>
    public bool ShowAngleViewField => Kind == MeasurementKind.Angle;
    public bool ShowDistanceAxisPicker => Kind != MeasurementKind.Angle && Kind != MeasurementKind.MeasurementRatio
                                          && Kind != MeasurementKind.Girth && Kind != MeasurementKind.TorsoTrace
                                          && Kind != MeasurementKind.MidlineProfile;

    /// <summary>True for Girth: the Axis cell shows the slice-reduction picker (<see cref="GirthAggregate"/>).</summary>
    public bool ShowGirthAggregateField => Kind == MeasurementKind.Girth;

    /// <summary>Display labels for <see cref="GirthAggregate"/>.</summary>
    public static IReadOnlyList<GirthAggregateOption> GirthAggregateOptions { get; } = new[]
    {
        new GirthAggregateOption(GirthAggregate.Max, "Fullest slice (Max)"),
        new GirthAggregateOption(GirthAggregate.Min, "Narrowest slice (Min)"),
        new GirthAggregateOption(GirthAggregate.Mean, "Average slice (Mean)"),
    };

    public IReadOnlyList<GirthAggregateOption> GirthAggregateOptionsList => GirthAggregateOptions;

    /// <summary>True for TorsoTrace: the Axis cell shows the trace-metric picker (<see cref="TraceMetric"/>).</summary>
    public bool ShowTraceMetricField => Kind == MeasurementKind.TorsoTrace;

    /// <summary>Display labels for <see cref="TorsoTraceMetric"/>.</summary>
    public static IReadOnlyList<TraceMetricOption> TraceMetricOptions { get; } = new[]
    {
        new TraceMetricOption(TorsoTraceMetric.StemWindowFlare, "Stem flare"),
        new TraceMetricOption(TorsoTraceMetric.StemWindowLength, "Stem window height"),
        new TraceMetricOption(TorsoTraceMetric.LatFlare, "Lat flare"),
    };

    public IReadOnlyList<TraceMetricOption> TraceMetricOptionsList => TraceMetricOptions;

    /// <summary>True for MidlineProfile: the Axis cell shows the profile-metric picker (<see cref="ProfileMetric"/>).</summary>
    public bool ShowProfileMetricField => Kind == MeasurementKind.MidlineProfile;

    /// <summary>Display labels for <see cref="MidlineProfileMetric"/>.</summary>
    public static IReadOnlyList<ProfileMetricOption> ProfileMetricOptions { get; } = new[]
    {
        new ProfileMetricOption(MidlineProfileMetric.LowerBellyBulge, "Lower belly bulge"),
        new ProfileMetricOption(MidlineProfileMetric.BellyDepth, "Belly depth"),
        new ProfileMetricOption(MidlineProfileMetric.BellyLead, "Belly ahead of A"),
        new ProfileMetricOption(MidlineProfileMetric.BellySagitta, "Whole belly bulge"),
        new ProfileMetricOption(MidlineProfileMetric.BellyCrease, "Crease above the belly"),
        new ProfileMetricOption(MidlineProfileMetric.LowerBellySignedBulge, "Lower belly bulge (signed)"),
    };

    public IReadOnlyList<ProfileMetricOption> ProfileMetricOptionsList => ProfileMetricOptions;

    /// <summary>True for MeasurementRatio: the A / B cells show measurement-name pickers (numerator,
    /// denominator) instead of key-vertex pickers.</summary>
    public bool ShowMeasurementRefFields => Kind == MeasurementKind.MeasurementRatio;
    public bool ShowVertexRefPickersAB => Kind != MeasurementKind.MeasurementRatio;

    /// <summary>True for the region-reading kinds (RegionVolume, Girth, TorsoTrace): the grid enables the Region
    /// dropdown.</summary>
    public bool ShowRegionField => MeasurementMath.ReadsRegion(Kind);

    /// <summary>The vertex-ref columns are enabled for the distance/ratio kinds, for TorsoTrace (its sternum
    /// points, alongside the region) and for MidlineProfile (the navel, in A), and disabled for RegionVolume / Girth.</summary>
    public bool ShowVertexRefFields => !MeasurementMath.ReadsRegion(Kind) || Kind == MeasurementKind.TorsoTrace
                                       || Kind == MeasurementKind.MidlineProfile;

    /// <summary>Display-friendly labels for <see cref="MeasurementAxis"/>. Viewer positions are in
    /// HelixToolkit Y-up space (see BodySlideDeformer remarks), so X=left/right, Y=up/down, Z=front/back.</summary>
    public static IReadOnlyList<AxisOption> AxisOptions { get; } = new[]
    {
        new AxisOption(MeasurementAxis.X, "X (Horizontal)"),
        new AxisOption(MeasurementAxis.Y, "Y (Vertical)"),
        new AxisOption(MeasurementAxis.Z, "Z (Depth)"),
    };

    public IReadOnlyList<AxisOption> AxisOptionsList => AxisOptions;

    /// <summary>Display-friendly labels for the nullable per-pair axis used by RatioDistance. The 3D entry
    /// (Value = null) preserves the pre-fix behavior where ratios were full Euclidean lengths.</summary>
    public static IReadOnlyList<RatioAxisOption> RatioAxisOptions { get; } = new[]
    {
        new RatioAxisOption(null, "3D (Length)"),
        new RatioAxisOption(MeasurementAxis.X, "X (Horizontal)"),
        new RatioAxisOption(MeasurementAxis.Y, "Y (Vertical)"),
        new RatioAxisOption(MeasurementAxis.Z, "Z (Depth)"),
    };

    public IReadOnlyList<RatioAxisOption> RatioAxisOptionsList => RatioAxisOptions;

    /// <summary>View choices for an Angle: full 3D, or projected by looking along one axis.</summary>
    public static IReadOnlyList<RatioAxisOption> AngleViewOptions { get; } = new[]
    {
        new RatioAxisOption(null, "3D"),
        new RatioAxisOption(MeasurementAxis.X, "Side view (along X)"),
        new RatioAxisOption(MeasurementAxis.Y, "Top view (along Y)"),
        new RatioAxisOption(MeasurementAxis.Z, "Front view (along Z)"),
    };

    public IReadOnlyList<RatioAxisOption> AngleViewOptionsList => AngleViewOptions;

    public MeasurementDefinition DumpToModel()
    {
        bool isRatio = Kind == MeasurementKind.MeasurementRatio;
        var refs = new List<string>();
        if (!isRatio && !string.IsNullOrEmpty(VertexRefA)) refs.Add(VertexRefA);
        if (!isRatio && MeasurementMath.VertexRefCount(Kind) >= 2 && !string.IsNullOrEmpty(VertexRefB)) refs.Add(VertexRefB);
        if (MeasurementMath.VertexRefCount(Kind) >= 3 && !string.IsNullOrEmpty(VertexRefC)) refs.Add(VertexRefC);
        if (MeasurementMath.VertexRefCount(Kind) == 4 && !string.IsNullOrEmpty(VertexRefD)) refs.Add(VertexRefD);
        return new MeasurementDefinition
        {
            Name = Name?.Trim() ?? "",
            Kind = Kind,
            Axis = Axis,
            NumeratorAxis = Kind == MeasurementKind.RatioDistance ? NumeratorAxis : null,
            DenominatorAxis = Kind == MeasurementKind.RatioDistance ? DenominatorAxis : null,
            AngleViewAxis = Kind == MeasurementKind.Angle ? AngleViewAxis : null,
            VertexRefNames = refs,
            RegionRefName = MeasurementMath.ReadsRegion(Kind) ? (RegionRefName?.Trim() ?? "") : "",
            GirthAggregate = Kind == MeasurementKind.Girth ? GirthAggregate : GirthAggregate.Max,
            GirthStep = Kind == MeasurementKind.Girth ? GirthStep : 1.0f,
            TraceMetric = Kind == MeasurementKind.TorsoTrace ? TraceMetric : TorsoTraceMetric.StemWindowFlare,
            ProfileMetric = Kind == MeasurementKind.MidlineProfile ? ProfileMetric : MidlineProfileMetric.LowerBellyBulge,
            MeasurementRefNames = isRatio
                ? new List<string> { MeasurementRefA?.Trim() ?? "", MeasurementRefB?.Trim() ?? "" }
                : new List<string>(),
            Enabled = Enabled,
        };
    }
}

/// <summary>Paired (value, display-label) for a MidlineProfile row's metric ComboBox.</summary>
public sealed class ProfileMetricOption
{
    public ProfileMetricOption(MidlineProfileMetric value, string label)
    {
        Value = value;
        Label = label;
    }
    public MidlineProfileMetric Value { get; }
    public string Label { get; }
}

/// <summary>Paired (value, display-label) for a TorsoTrace row's metric ComboBox.</summary>
public sealed class TraceMetricOption
{
    public TraceMetricOption(TorsoTraceMetric value, string label)
    {
        Value = value;
        Label = label;
    }
    public TorsoTraceMetric Value { get; }
    public string Label { get; }
}

/// <summary>Paired (value, display-label) for a Girth row's slice-reduction ComboBox.</summary>
public sealed class GirthAggregateOption
{
    public GirthAggregateOption(GirthAggregate value, string label)
    {
        Value = value;
        Label = label;
    }
    public GirthAggregate Value { get; }
    public string Label { get; }
}

/// <summary>Paired (value, display-label) for the axis ComboBox in the measurement grid.</summary>
public sealed class AxisOption
{
    public AxisOption(MeasurementAxis value, string label)
    {
        Value = value;
        Label = label;
    }
    public MeasurementAxis Value { get; }
    public string Label { get; }
}

/// <summary>Paired (value, display-label) for the per-pair Ratio axis ComboBox. Value is nullable —
/// null encodes "use full 3D length" (the pre-fix default), so ratios that should stay 3D (e.g. the
/// arm-thickness diagonal) just leave the field unset.</summary>
public sealed class RatioAxisOption
{
    public RatioAxisOption(MeasurementAxis? value, string label)
    {
        Value = value;
        Label = label;
    }
    public MeasurementAxis? Value { get; }
    public string Label { get; }
}

/// <summary>Row VM for a <see cref="MeasurementRule"/>.</summary>
public class VM_MeasurementRule : VM
{
    private readonly VM_BodyTypeProfile _parent;
    private readonly string _id;

    public VM_MeasurementRule(MeasurementRule source, VM_BodyTypeProfile parent)
    {
        _parent = parent;
        _id = source.Id ?? Guid.NewGuid().ToString("N");
        DescriptorCategory = source.Descriptor?.Category ?? "";
        DescriptorValue = source.Descriptor?.Value ?? "";
        IsDraft = source.IsDraft;
        Gender = source.Gender;
        Description = source.Description ?? "";

        if (source.GroupsORlogic != null)
        {
            foreach (var g in source.GroupsORlogic)
            {
                if (g == null) continue;
                Groups.Add(new VM_AndGatedMeasurementGroup(g, this));
            }
        }

        AddGroup = new RelayCommand(
            canExecute: _ => true,
            execute: _ => Groups.Add(new VM_AndGatedMeasurementGroup(new AndGatedMeasurementGroup(), this)));

        DeleteCommand = new RelayCommand(
            canExecute: _ => true,
            execute: _ => _parent.Rules.Remove(this));

        PromoteFromDraft = new RelayCommand(
            canExecute: _ => IsDraft,
            execute: _ => IsDraft = false);
    }

    /// <summary>Stable identifier for this rule (Guid string). Set on construction from the
    /// source model's Id (auto-generated if missing) and never mutated; round-trips through
    /// <see cref="DumpToModel"/> so the same rule keeps the same Id across save/load. Used as
    /// the patch-import match key — wholesale-replace doesn't need it, but partial patches
    /// (<c>IsPatch: true</c>) identify rules by Id to add/replace/delete them in place.</summary>
    public string Id => _id;

    public string DescriptorCategory { get; set; }
    public string DescriptorValue { get; set; }
    public bool IsDraft { get; set; }

    /// <summary>Per-rule gender filter (Either / Male / Female). Bound to the Gender ComboBox
    /// in the Rules tab. Round-trips through <see cref="DumpToModel"/> + ctor so it persists
    /// across saves and JSON load/save. Default Either preserves legacy behavior.</summary>
    public RuleGender Gender { get; set; } = RuleGender.Either;

    /// <summary>Free-text note on what the rule's whole predicate captures; round-trips via
    /// <see cref="MeasurementRule.Description"/>. Documentation only.</summary>
    public string Description { get; set; } = "";

    /// <summary>Bound to the Gender ComboBox.ItemsSource on the Rules tab. Static — the enum
    /// values are fixed at compile time.</summary>
    public static IReadOnlyList<RuleGender> AvailableGenders { get; } = new[]
    {
        RuleGender.Either, RuleGender.Male, RuleGender.Female,
    };

    public ObservableCollection<VM_AndGatedMeasurementGroup> Groups { get; } = new();

    public RelayCommand AddGroup { get; }
    public RelayCommand DeleteCommand { get; }
    public RelayCommand PromoteFromDraft { get; }

    public ObservableCollection<BodyShapeDescriptor.LabelSignature> AvailableDescriptors => _parent.AvailableDescriptors;

    /// <summary>Owning profile — exposed so child conditions can navigate up for cycle
    /// detection and safe-ref enumeration without re-walking the VM tree.</summary>
    public VM_BodyTypeProfile ParentProfile => _parent;

    /// <summary>Bound to the Descriptor Category ComboBox.ItemsSource on the Rules tab.</summary>
    public IEnumerable<string> AvailableDescriptorCategories => _parent.AvailableDescriptorCategories;

    /// <summary>Bound to the Descriptor Value ComboBox.ItemsSource on the Rules tab. Filters
    /// by the rule's currently-selected <see cref="DescriptorCategory"/>; Fody re-evaluates
    /// this property when DescriptorCategory raises PropertyChanged, so the Value dropdown
    /// updates automatically on Category change.</summary>
    public IEnumerable<string> AvailableDescriptorValues => _parent.AvailableDescriptorValuesFor(DescriptorCategory);

    public IEnumerable<string> AvailableMeasurementNames => _parent.AvailableMeasurementNames;

    public void RemoveGroup(VM_AndGatedMeasurementGroup group) => Groups.Remove(group);

    public MeasurementRule DumpToModel()
    {
        return new MeasurementRule
        {
            Id = _id,
            Descriptor = new BodyShapeDescriptor.LabelSignature
            {
                Category = DescriptorCategory?.Trim() ?? "",
                Value = DescriptorValue?.Trim() ?? "",
            },
            IsDraft = IsDraft,
            Gender = Gender,
            Description = Description?.Trim() ?? "",
            GroupsORlogic = Groups.Select(g => g.DumpToModel()).ToList(),
        };
    }
}

/// <summary>Row VM for an <see cref="AndGatedMeasurementGroup"/>.</summary>
public class VM_AndGatedMeasurementGroup : VM
{
    private readonly VM_MeasurementRule _parent;

    public VM_AndGatedMeasurementGroup(AndGatedMeasurementGroup source, VM_MeasurementRule parent)
    {
        _parent = parent;
        IsDisabled = source.IsDisabled;
        Description = source.Description ?? "";

        if (source.ConditionsANDlogic != null)
        {
            foreach (var c in source.ConditionsANDlogic)
            {
                if (c == null) continue;
                Conditions.Add(new VM_MeasurementCondition(c, this));
            }
        }

        AddCondition = new RelayCommand(
            canExecute: _ => true,
            execute: _ => Conditions.Add(new VM_MeasurementCondition(new MeasurementCondition(), this)));

        DeleteCommand = new RelayCommand(
            canExecute: _ => true,
            execute: _ => _parent.RemoveGroup(this));

        // Temp-edit session controls. The session state itself (snapshot + baseline match set)
        // lives on the owning profile because the diff is displayed in the profile-level
        // "matching presets" list; these commands just route up to it. See
        // VM_BodyTypeProfile.BeginTempEdit / SaveTempEdit / DiscardTempEdit.
        StartTempEdit = new RelayCommand(
            canExecute: _ => !IsTempEditing,
            execute: _ => _parent.ParentProfile?.BeginTempEdit(this));

        SaveTempEdit = new RelayCommand(
            canExecute: _ => IsTempEditing,
            execute: _ => _parent.ParentProfile?.SaveTempEdit(this));

        DiscardTempEdit = new RelayCommand(
            canExecute: _ => IsTempEditing,
            execute: _ => _parent.ParentProfile?.DiscardTempEdit(this));
    }

    public ObservableCollection<VM_MeasurementCondition> Conditions { get; } = new();
    public RelayCommand AddCondition { get; }
    public RelayCommand DeleteCommand { get; }

    /// <summary>Commands backing the per-branch "Temp Edits" / "Save" / "Discard" buttons in the
    /// Rules tab. While <see cref="IsTempEditing"/> is true the "Temp Edits" button is hidden and
    /// the other two are shown.</summary>
    public RelayCommand StartTempEdit { get; }
    public RelayCommand SaveTempEdit { get; }
    public RelayCommand DiscardTempEdit { get; }

    /// <summary>True while this branch is the active temp-edit target. Drives the button swap
    /// (Temp Edits ⇄ Save/Discard) and tells the profile's matching-presets list to render the
    /// green/red conform-diff against the baseline captured when the session began. Set only by
    /// <see cref="VM_BodyTypeProfile.BeginTempEdit"/> / <see cref="VM_BodyTypeProfile.SaveTempEdit"/>
    /// / <see cref="VM_BodyTypeProfile.DiscardTempEdit"/>.</summary>
    public bool IsTempEditing { get; set; } = false;

    /// <summary>Restores this branch's conditions (and disabled flag) from a model snapshot —
    /// used by Discard to revert temp edits. Clearing/re-adding <see cref="Conditions"/> drives
    /// the editor's CollectionChanged hooks, so scan invalidation re-wires automatically.</summary>
    public void RestoreFrom(AndGatedMeasurementGroup model)
    {
        if (model == null) return;
        IsDisabled = model.IsDisabled;
        Description = model.Description ?? "";
        Conditions.Clear();
        if (model.ConditionsANDlogic != null)
        {
            foreach (var c in model.ConditionsANDlogic)
            {
                if (c == null) continue;
                Conditions.Add(new VM_MeasurementCondition(c, this));
            }
        }
    }

    /// <summary>When true the evaluator skips this OR-branch (see
    /// <see cref="MeasurementMath.RuleMatches"/>) — equivalent to deleting it without
    /// losing the conditions. Bound to the "Disable" checkbox on each branch in the Rules
    /// tab; round-trips via <see cref="AndGatedMeasurementGroup.IsDisabled"/> through
    /// <see cref="DumpToModel"/>. Fody auto-raises PropertyChanged so the scan-invalidation
    /// subscription on the editor flips the cache stale and the debounced auto-rebuild
    /// re-derives MatchingPresets without the disabled branch's contribution.</summary>
    public bool IsDisabled { get; set; } = false;

    /// <summary>UI helper bound to the disabled-branch greyed-out style. Inverse of
    /// <see cref="IsDisabled"/> so the existing controls (which were authored before the
    /// disable feature) don't have to rewrite their bindings to use a Converter. Fody
    /// re-fires PropertyChanged automatically because the expression references IsDisabled.</summary>
    public bool IsEnabled => !IsDisabled;

    /// <summary>Free-text note on what this OR-branch catches; round-trips via
    /// <see cref="AndGatedMeasurementGroup.Description"/>. Documentation only.</summary>
    public string Description { get; set; } = "";

    public IEnumerable<string> AvailableMeasurementNames => _parent.AvailableMeasurementNames;

    /// <summary>Owning rule. Exposed so child conditions can navigate up to the profile
    /// (e.g. to compute cycle-safe descriptor-ref candidates).</summary>
    public VM_MeasurementRule ParentRule => _parent;

    public void RemoveCondition(VM_MeasurementCondition condition) => Conditions.Remove(condition);

    public AndGatedMeasurementGroup DumpToModel() => new()
    {
        IsDisabled = IsDisabled,
        Description = Description?.Trim() ?? "",
        ConditionsANDlogic = Conditions.Select(c => c.DumpToModel()).ToList(),
    };
}

/// <summary>Row VM for a <see cref="MeasurementCondition"/>.</summary>
public class VM_MeasurementCondition : VM
{
    private readonly VM_AndGatedMeasurementGroup _parent;

    public VM_MeasurementCondition(MeasurementCondition source, VM_AndGatedMeasurementGroup parent)
    {
        _parent = parent;
        Kind = source.Kind;
        MeasurementName = source.MeasurementName ?? "";
        Comparator = source.Comparator;
        Value = source.Value;
        ValueText = Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        RefCategory = source.RefCategory ?? "";
        RefValue = source.RefValue ?? "";
        Negate = source.Negate;
        SliderName = source.SliderName ?? "";
        SliderType = source.SliderType;

        DeleteCommand = new RelayCommand(
            canExecute: _ => true,
            execute: _ => _parent.RemoveCondition(this));

        // Recompute the live readout when the user edits any field that changes what the condition
        // tests. Subscribed after the initial field assignments above so the ctor doesn't churn it;
        // the one explicit call below seeds it (covers "+ Condition" while a preset is previewed).
        PropertyChanged += OnSelfPropertyChanged;
        RefreshLiveReadout();
    }

    private void OnSelfPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(Kind):
            case nameof(Comparator):
            case nameof(Value):
            case nameof(MeasurementName):
            case nameof(RefCategory):
            case nameof(RefValue):
            case nameof(Negate):
            case nameof(SliderName):
            case nameof(SliderType):
                RefreshLiveReadout();
                break;
        }
    }

    /// <summary>Selects the row's display + persistence shape. Toggling this between
    /// <see cref="MeasurementConditionKind.Measurement"/> and
    /// <see cref="MeasurementConditionKind.DescriptorRef"/> swaps the visible XAML controls
    /// (via the <see cref="IsMeasurementKind"/> / <see cref="IsDescriptorRefKind"/>
    /// triggers); the underlying fields for the inactive kind stay in memory so toggling
    /// back doesn't lose the user's prior values.</summary>
    public MeasurementConditionKind Kind { get; set; }

    // --- Measurement-kind fields ---
    public string MeasurementName { get; set; }
    public MeasurementComparator Comparator { get; set; }

    /// <summary>The threshold compared against the measurement. Model-facing — read by
    /// <see cref="DumpToModel"/> and the evaluator. The UI never binds this directly; it binds
    /// <see cref="ValueText"/> (see that property for why).</summary>
    public float Value { get; set; }

    /// <summary>String proxy the Rules-tab threshold box binds to. Binding a float directly with
    /// <c>UpdateSourceTrigger=PropertyChanged</c> drops a trailing "." — each keystroke round-trips
    /// the text through the float, and 1.0 formats back to "1", so the decimal point can never be
    /// typed. Routing through a string keeps the raw text (incl. a half-typed "1." or leading ".")
    /// while still pushing every parseable value to <see cref="Value"/> live, so the matching-preset
    /// recompute and temp-edit diff stay per-keystroke. Parsing is invariant-culture so "." is
    /// always the decimal separator regardless of OS locale.</summary>
    public string ValueText { get; set; } = "0";

    /// <summary>Fody hook: push a parseable <see cref="ValueText"/> into <see cref="Value"/>. Partial
    /// or invalid input ("", "-", "1.", ".") leaves Value at its last good number, so the recompute
    /// uses the last committed value until the user finishes typing.</summary>
    private void OnValueTextChanged()
    {
        if (float.TryParse(ValueText,
                System.Globalization.NumberStyles.Float | System.Globalization.NumberStyles.AllowLeadingSign,
                System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            && Value != parsed)
        {
            Value = parsed;
        }
    }

    /// <summary>Fody hook: keep <see cref="ValueText"/> in sync when <see cref="Value"/> is set from
    /// the model or programmatically — but don't clobber an in-progress edit whose text already
    /// parses to the same number (e.g. "1." mid-typing of "1.5"), which would re-eat the decimal.</summary>
    private void OnValueChanged()
    {
        if (!float.TryParse(ValueText,
                System.Globalization.NumberStyles.Float | System.Globalization.NumberStyles.AllowLeadingSign,
                System.Globalization.CultureInfo.InvariantCulture, out var cur)
            || cur != Value)
        {
            ValueText = Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    // --- DescriptorRef-kind fields ---
    public string RefCategory { get; set; }
    public string RefValue { get; set; }
    public bool Negate { get; set; }

    // --- Slider-kind fields (Comparator and Value are shared with the Measurement kind) ---
    public string SliderName { get; set; } = "";
    public BodySliderType SliderType { get; set; } = BodySliderType.Interpolated;

    /// <summary>The owning profile's slider-name list (catalog first).</summary>
    public ObservableCollection<string>? AvailableSliderNames => _parent?.ParentRule?.ParentProfile?.AvailableSliderNames;

    /// <summary>Live readout shown to the right of the condition: for a Measurement condition the
    /// previewed preset's value of the measurement (e.g. "32.4500"); for a DescriptorRef condition
    /// "Match" / "Not Match" (honoring <see cref="Negate"/>). "—" when no preset is loaded or the
    /// value can't be resolved. Recomputed by <see cref="RefreshLiveReadout"/>.</summary>
    public string ConditionReadout { get; private set; } = "";

    /// <summary>Whether the previewed preset satisfies this condition: true → green badge, false →
    /// red, null → neutral (no live data). Drives the readout's foreground via XAML triggers.</summary>
    public bool? ConditionConforms { get; private set; }

    /// <summary>Recomputes <see cref="ConditionReadout"/> / <see cref="ConditionConforms"/> against
    /// the currently-previewed preset. Measurement conditions read the named measurement's
    /// <see cref="VM_MeasurementDefinition.LiveValue"/> and test it with the condition's comparator;
    /// DescriptorRef conditions test membership in <see cref="VM_BodyTypeProfile.PreviewMatchedDescriptors"/>,
    /// applying <see cref="Negate"/>, so "NOT X" on a preset that isn't X reads "Match" (green).</summary>
    public void RefreshLiveReadout()
    {
        var profile = _parent?.ParentRule?.ParentProfile;
        if (profile == null) { ConditionReadout = ""; ConditionConforms = null; return; }

        if (Kind == MeasurementConditionKind.Slider)
        {
            if (string.IsNullOrWhiteSpace(SliderName)) { ConditionReadout = ""; ConditionConforms = null; return; }
            var model = DumpToModel();
            var sample = profile.PreviewSliderSample;
            var sliderValue = MeasurementMath.ReadSliderValue(model, sample);
            if (sliderValue is not float sv) { ConditionReadout = sample == null ? "—" : "unset"; ConditionConforms = sample == null ? null : false; return; }
            ConditionReadout = sv.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
            ConditionConforms = MeasurementMath.SliderConditionMatches(model, sample);
            return;
        }

        if (Kind == MeasurementConditionKind.Measurement)
        {
            var name = (MeasurementName ?? "").Trim();
            if (name.Length == 0) { ConditionReadout = ""; ConditionConforms = null; return; }

            VM_MeasurementDefinition? def = null;
            foreach (var m in profile.Measurements)
            {
                if (m == null) continue;
                if (string.Equals((m.Name ?? "").Trim(), name, StringComparison.Ordinal)) { def = m; break; }
            }
            if (def?.LiveValue is not float live) { ConditionReadout = "—"; ConditionConforms = null; return; }

            // F4 so the display exposes the digits the full-precision comparison actually
            // tests; at F2 a live value of e.g. 1.1362 rendered as "1.14" yet failed ">= 1.14".
            ConditionReadout = live.ToString("F4", System.Globalization.CultureInfo.InvariantCulture);
            ConditionConforms = MeasurementMath.Compare(live, Comparator, Value);
        }
        else // DescriptorRef
        {
            if (string.IsNullOrEmpty(RefCategory) || string.IsNullOrEmpty(RefValue))
            {
                ConditionReadout = ""; ConditionConforms = null; return;
            }
            if (!profile.HasLivePreview) { ConditionReadout = "—"; ConditionConforms = null; return; }

            bool present = profile.PreviewMatchedDescriptors.Contains((RefCategory, RefValue));
            bool conforms = Negate ? !present : present;
            ConditionReadout = conforms ? "Match" : "Not Match";
            ConditionConforms = conforms;
        }
    }

    public RelayCommand DeleteCommand { get; }

    /// <summary>True when <see cref="MeasurementName"/> is empty or matches an existing
    /// <see cref="VM_MeasurementDefinition"/> in the parent profile. False when it names a
    /// measurement that no longer exists (typically because the user deleted it after this
    /// condition was authored). Set by <see cref="VM_BodyTypeProfile.RecomputeConditionRefValidity"/>;
    /// defaults to true so freshly-loaded conditions don't flash red before the first
    /// recompute. Surfaces in the Rules tab as a red wash on the MeasurementName combo.</summary>
    public bool IsMeasurementRefValid { get; set; } = true;

    /// <summary>True when this Measurement-kind condition names a measurement that exists but is disabled
    /// (<see cref="MeasurementDefinition.Enabled"/> = false), so it is never cached and the condition can never
    /// match -- including when it is the operand of an enabled ratio, which computes it only for the ratio. Set by <see cref="VM_BodyTypeProfile.RecomputeConditionRefValidity"/>; drives an amber warning.</summary>
    public bool IsMeasurementRefDisabled { get; set; } = false;

    public IEnumerable<string> AvailableMeasurementNames => _parent.AvailableMeasurementNames;

    /// <summary>Drives XAML visibility for the Measurement-kind controls.</summary>
    public bool IsMeasurementKind => Kind == MeasurementConditionKind.Measurement;

    /// <summary>Drives XAML visibility for the DescriptorRef-kind controls.</summary>
    public bool IsDescriptorRefKind => Kind == MeasurementConditionKind.DescriptorRef;

    /// <summary>Drives XAML visibility for the Slider-kind controls.</summary>
    public bool IsSliderKind => Kind == MeasurementConditionKind.Slider;

    /// <summary>Drives XAML visibility for the comparator + threshold shared by the Measurement and Slider kinds.</summary>
    public bool IsThresholdKind => Kind == MeasurementConditionKind.Measurement || Kind == MeasurementConditionKind.Slider;

    /// <summary>Available enum values for the Kind ComboBox in the Rules tab.</summary>
    public static IReadOnlyList<MeasurementConditionKind> KindOptions { get; } = new[]
    {
        MeasurementConditionKind.Measurement,
        MeasurementConditionKind.DescriptorRef,
        MeasurementConditionKind.Slider,
    };

    /// <summary>Cycle-filtered list of descriptor Categories the user can reference from
    /// this DescriptorRef condition. Computed by enumerating
    /// <see cref="VM_BodyTypeProfile.GetSafeDescriptorRefsForCondition"/> with this row's
    /// (rule, group, condition) coordinates so the editing condition's existing ref is
    /// excluded from the cycle check. Snapshotted at access time; the dropdown picks up
    /// changes the next time the user opens it.</summary>
    public IEnumerable<string> AvailableRefCategories
    {
        get
        {
            var safe = ResolveSafeRefs();
            return safe
                .Select(t => t.Category)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(c => c, StringComparer.Ordinal);
        }
    }

    /// <summary>Cycle-filtered Values for the currently-selected <see cref="RefCategory"/>.
    /// Fody re-evaluates this when <see cref="RefCategory"/> changes, so the Value dropdown
    /// refilters automatically on Category change.</summary>
    public IEnumerable<string> AvailableRefValues
    {
        get
        {
            if (string.IsNullOrEmpty(RefCategory)) return Array.Empty<string>();
            var safe = ResolveSafeRefs();
            return safe
                .Where(t => string.Equals(t.Category, RefCategory, StringComparison.Ordinal))
                .Select(t => t.Value)
                .OrderBy(v => v, StringComparer.Ordinal);
        }
    }

    private IEnumerable<(string Category, string Value)> ResolveSafeRefs()
    {
        var rule = _parent.ParentRule;
        var profile = rule.ParentProfile;
        int ruleIdx = profile.IndexOfRule(rule);
        int groupIdx = rule.Groups.IndexOf(_parent);
        int condIdx = _parent.Conditions.IndexOf(this);
        return profile.GetSafeDescriptorRefsForCondition(ruleIdx, groupIdx, condIdx);
    }

    public MeasurementCondition DumpToModel() => new()
    {
        Kind = Kind,
        MeasurementName = MeasurementName?.Trim() ?? "",
        Comparator = Comparator,
        Value = Value,
        RefCategory = RefCategory?.Trim() ?? "",
        RefValue = RefValue?.Trim() ?? "",
        Negate = Negate,
        SliderName = SliderName?.Trim() ?? "",
        SliderType = SliderType,
    };
}

/// <summary>Row VM for one rule whose predicate matched the currently-loaded preset's live
/// measurements. Includes draft rules that would be skipped by the real classifier pipeline,
/// so the user can calibrate thresholds before promoting.</summary>
public class VM_PreviewMatch : VM
{
    public string Category { get; set; } = "";
    public string Value { get; set; } = "";
    public bool IsDraft { get; set; }

    /// <summary>Line showing which measurement values satisfied which thresholds in the
    /// matched AND-group — e.g., <c>chest_proj_to_chest_width=0.370 &gt;= 0.320  AND
    /// chest_proj_to_chest_width=0.370 &lt; 0.400</c>. Helps the user see exactly why a
    /// descriptor fired.</summary>
    public string ConditionTrace { get; set; } = "";

    public string DescriptorDisplay =>
        IsDraft ? $"{Category}: {Value}  (draft)" : $"{Category}: {Value}";

    /// <summary>Green for promoted matches, orange for drafts. Makes calibration status
    /// readable at a glance.</summary>
    public Brush DisplayBrush => IsDraft ? Brushes.DarkOrange : Brushes.DarkGreen;
}

/// <summary>Row VM for the Match Presets results list — one row per (preset, weight) combo
/// that matched the filter, so keyboard arrow navigation iterates through every conforming
/// weight for every conforming preset. Loading the row applies the preset at this row's
/// specific weight.</summary>
public class VM_PresetScanRow : VM
{
    public VM_PresetScanRow(
        string presetLabel,
        Gender gender,
        int weight,
        IReadOnlyList<BodyShapeDescriptor.LabelSignature> matches)
    {
        PresetLabel = presetLabel ?? "";
        Gender = gender;
        Weight = weight;
        Matches = matches ?? Array.Empty<BodyShapeDescriptor.LabelSignature>();
    }

    public string PresetLabel { get; }
    public Gender Gender { get; }
    public int Weight { get; }
    public IReadOnlyList<BodyShapeDescriptor.LabelSignature> Matches { get; }

    public string Display => $"{PresetLabel}  (W{Weight}, {Gender})";

    /// <summary>Builds <see cref="DetailsTooltip"/> on demand. Assigned by
    /// <see cref="VM_BodyTypeProfileEditor.AssignRowReadouts"/> on every list refresh, which
    /// is what captures the current toggle / sort state — a row built by an older refresh is
    /// never reused, so the closure can't go stale.</summary>
    internal Func<VM_PresetScanRow, string> DetailsTooltipFactory { get; set; }

    /// <summary>Margin-based "how strongly does this preset match the selected descriptor's
    /// rule" score, populated by <see cref="VM_BodyTypeProfileEditor.RefreshMatchingPresets"/>
    /// when sorting is active. Null when no descriptor is selected, when multiple are selected,
    /// when sorting is off, or when no rule for the selected descriptor exists yet. Higher =
    /// matches more deeply past the threshold. Display in the row template via
    /// <see cref="ScoreDisplay"/> rather than reading this directly — null vs zero is a
    /// meaningful distinction the formatter handles.</summary>
    public double? Score { get; set; }

    /// <summary>Pre-formatted score string for the row template. Empty when <see cref="Score"/>
    /// is null. Unit suffix differs by mode so the user can tell at a glance which metric
    /// produced the number (σ vs %). Always written together with <see cref="Score"/>.</summary>
    public string ScoreDisplay { get; set; } = "";

    /// <summary>Multi-line tooltip carrying this row's full descriptor readout: every
    /// Category the scan assigned, alphabetically, with the assigned value's margin score and
    /// — when "Show Closest Assignment" is on — the runner-up value and the gap to it. This is
    /// where the row's detail lives; the list itself shows only name / weight / gender.
    /// <para>Computed on first read (the WPF binding fires when the ListBox realizes the
    /// container, so a virtualized list only pays for visible rows) and memoized, since a
    /// tooltip re-opens on every hover. Empty string when no factory was assigned.</para></summary>
    public string DetailsTooltip
    {
        get
        {
            if (!_detailsTooltipBuilt)
            {
                _detailsTooltip = DetailsTooltipFactory?.Invoke(this) ?? "";
                _detailsTooltipBuilt = true;
            }
            return _detailsTooltip;
        }
    }

    /// <summary>Builds <see cref="ClosestAssignmentDisplay"/> on demand. Assigned alongside
    /// <see cref="DetailsTooltipFactory"/> by <see cref="VM_BodyTypeProfileEditor.AssignRowReadouts"/>,
    /// so it captures the same refresh's toggle / filter / sort state. Left null - which
    /// renders the readout empty - whenever that refresh had no single scored descriptor to
    /// name a runner-up for.</summary>
    internal Func<VM_PresetScanRow, string> ClosestAssignmentFactory { get; set; }

    /// <summary>Inline "Next closest: {Value} ({gap})" readout for the value this row carries
    /// in the filtered Category: the best-scoring value in that Category the row did <i>not</i>
    /// receive, and the margin separating the two. Reads as "how far this row sits from losing
    /// its label to that rival". Empty when "Show Closest Assignment" is off, when the filter
    /// doesn't pin exactly one descriptor value (no single subject to rank rivals against), or
    /// when the Category has no scorable rival.
    /// <para>Computed on first read and memoized, exactly like <see cref="DetailsTooltip"/> -
    /// the binding fires when the ListBox realizes the container, so a virtualized list pays
    /// one rival-ranking pass per <i>visible</i> row rather than per staged row.</para></summary>
    public string ClosestAssignmentDisplay
    {
        get
        {
            if (!_closestAssignmentBuilt)
            {
                _closestAssignment = ClosestAssignmentFactory?.Invoke(this) ?? "";
                _closestAssignmentBuilt = true;
            }
            return _closestAssignment;
        }
    }

    private string _detailsTooltip = "";
    private bool _detailsTooltipBuilt;
    private string _closestAssignment = "";
    private bool _closestAssignmentBuilt;
}

/// <summary>Weight-filter toggle for the Match Presets tab. One per weight slot observed
/// in the scan cache. <see cref="IsSelected"/> change fires the parent editor's
/// <see cref="VM_BodyTypeProfileEditor.RefreshMatchingPresets"/>.</summary>
public class VM_WeightFilterOption : VM
{
    public int Weight { get; set; }
    public bool IsSelected { get; set; } = true;
    public string Display => $"W{Weight}";
}

/// <summary>Match Presets list sorting mode. Active only when exactly one descriptor value
/// is selected in the filter — that's the rule we score against. With zero or 2+ selected,
/// any value other than <see cref="Off"/> is treated as Off for that refresh (no single rule
/// to project against, so falling back to the default sort is more useful than picking an
/// arbitrary one).</summary>
public enum MarginScoreMode
{
    /// <summary>Default (Gender, PresetLabel, Weight) sort — pre-feature behavior.</summary>
    Off = 0,

    /// <summary>Margin (value − threshold, sign-flipped for &lt; comparators) divided by the
    /// std-dev of that measurement across the cached preset population. Reads as "this row
    /// clears the rule by N standard deviations." Most diagnostic for spotting outliers
    /// when measurements have very different units; falls back to PercentOfThreshold's
    /// formula when std-dev is undefined (≤1 sample) or zero (every preset has the same
    /// value for that measurement).</summary>
    StdDevNormalized = 1,

    /// <summary>Margin divided by |threshold|, so the score reads as a fractional excess
    /// past the line: 0.30 means 30 % past the threshold. Doesn't need population statistics,
    /// so it's stable across partial scans. Falls back to raw margin when |threshold| &lt; 1e-6
    /// (a threshold of exactly zero) since the percentage would otherwise blow up.</summary>
    PercentOfThreshold = 2,

    /// <summary>Same σ-normalized scoring as <see cref="StdDevNormalized"/>, but the row is
    /// scored against the rule for <see cref="VM_BodyTypeProfileEditor.SimilarityTarget"/>
    /// (a sibling descriptor value picked from a second dropdown) rather than the
    /// filter-selected rule. Surfaces how close each filter-matched preset is to *also*
    /// matching a different value in the same category — useful for tuning Pear/Hourglass
    /// or Rectangle/Inverted-Triangle boundaries. Degrades to the default sort when no
    /// target is picked or the target has no rules.</summary>
    SimilarityToStdDevNormalized = 3,

    /// <summary>Same %-of-threshold scoring as <see cref="PercentOfThreshold"/>, scored
    /// against the <see cref="VM_BodyTypeProfileEditor.SimilarityTarget"/> rule instead of
    /// the filter's. Companion to <see cref="SimilarityToStdDevNormalized"/>.</summary>
    SimilarityToPercentOfThreshold = 4,

    /// <summary>Sorts each row by the cached value of the measurement picked in
    /// <see cref="VM_BodyTypeProfileEditor.SelectedMeasurementForSort"/> (largest first).
    /// Independent of the descriptor filter — every (preset, weight) that survives the
    /// filter is scored as long as its cache entry contains a value for the picked
    /// measurement. Rows whose cache entry is missing the measurement fall to the bottom
    /// (unscored). No rule projection is involved, so this works even when the picked
    /// measurement isn't referenced by any rule.</summary>
    MeasurementValue = 5,
}

/// <summary>Convenience predicate kept next to the enum so call sites don't have to
/// enumerate every Similarity* member when they want "is the user comparing against
/// a different descriptor?" semantics. Added separately to avoid leaking implementation
/// details (like the integer values) into other files.</summary>
internal static class MarginScoreModeExtensions
{
    public static bool IsSimilarity(this MarginScoreMode mode)
        => mode == MarginScoreMode.SimilarityToStdDevNormalized
        || mode == MarginScoreMode.SimilarityToPercentOfThreshold;

    /// <summary>Underlying normalization the Similarity variant reuses. Returns
    /// <see cref="MarginScoreMode.Off"/> when called on a non-Similarity mode.</summary>
    public static MarginScoreMode SimilarityBaseMode(this MarginScoreMode mode) => mode switch
    {
        MarginScoreMode.SimilarityToStdDevNormalized => MarginScoreMode.StdDevNormalized,
        MarginScoreMode.SimilarityToPercentOfThreshold => MarginScoreMode.PercentOfThreshold,
        _ => MarginScoreMode.Off,
    };
}

/// <summary>(value, label) pair for the score-mode ComboBox so SelectedValuePath/DisplayMemberPath
/// can keep the enum out of XAML. Owned by <see cref="VM_BodyTypeProfileEditor.ScoreSortModeOptions"/>.</summary>
public sealed class MarginScoreOption
{
    public MarginScoreOption(MarginScoreMode value, string label)
    {
        Value = value;
        Label = label;
    }
    public MarginScoreMode Value { get; }
    public string Label { get; }
}

/// <summary>Top-level node in the Rules-tab tree. One per distinct Descriptor.Category
/// in <see cref="VM_BodyTypeProfile"/>'s <c>_parent.AvailableDescriptors</c>. Holds
/// child <see cref="VM_RuleTreeValueNode"/> instances and a rule-count rollup used in
/// the tree label.</summary>
public class VM_RuleTreeCategoryNode : VM
{
    private readonly VM_BodyTypeProfile _parent;

    public VM_RuleTreeCategoryNode(VM_BodyTypeProfile parent, string category)
    {
        _parent = parent;
        Category = category;
    }

    public string Category { get; }
    public ObservableCollection<VM_RuleTreeValueNode> Values { get; } = new();

    /// <summary>Sum of <see cref="VM_RuleTreeValueNode.RuleCount"/> across this Category's
    /// values. Set by <see cref="VM_BodyTypeProfile.RebuildRuleTree"/>.</summary>
    public int RuleCount { get; set; }

    public string DisplayLabel => RuleCount > 0 ? $"{Category} ({RuleCount})" : Category;

    /// <summary>True when the TreeView expanded this node. Bound TwoWay so the editor can
    /// snap expansion state programmatically when needed (e.g. after add-descriptor it auto-
    /// expands the affected branch).</summary>
    public bool IsExpanded { get; set; } = true;
}

/// <summary>Leaf node in the Rules-tab tree. Represents one TemplateDescriptor (Category,
/// Value) pair. Selecting this node filters <see cref="VM_BodyTypeProfile.FilteredRules"/>
/// to rules whose Descriptor matches exactly.</summary>
public class VM_RuleTreeValueNode : VM
{
    private readonly VM_BodyTypeProfile _parent;

    public VM_RuleTreeValueNode(VM_BodyTypeProfile parent, string category, string value)
    {
        _parent = parent;
        Category = category;
        Value = value;
    }

    public string Category { get; }
    public string Value { get; }

    /// <summary>Number of rules in the parent profile whose Descriptor matches this
    /// (Category, Value) exactly. Recomputed by <see cref="VM_BodyTypeProfile.RebuildRuleTree"/>
    /// — never edited directly here.</summary>
    public int RuleCount { get; set; }

    public string DisplayLabel => RuleCount > 0 ? $"{Value} ({RuleCount})" : Value;

    /// <summary>True when this Value is its Category's default fallback (the value a preset receives
    /// when no rule in the Category matches). TwoWay-bound to the Rules-tab "Make Default" checkbox.
    /// Delegates to the parent profile's canonical map (<see cref="VM_BodyTypeProfile.GetDefaultValueForCategory"/>)
    /// so the choice survives <see cref="VM_BodyTypeProfile.RebuildRuleTree"/>; the setter routes through
    /// <see cref="VM_BodyTypeProfile.SetDefaultValueForCategory"/>, which replaces any sibling that was
    /// previously the default (enforcing one-default-per-Category) and re-signals every sibling node.
    /// Not an auto-property — Fody can't weave it because the backing state lives on the parent.</summary>
    public bool IsDefault
    {
        get => string.Equals(_parent.GetDefaultValueForCategory(Category), Value, StringComparison.Ordinal);
        set => _parent.SetDefaultValueForCategory(Category, value ? Value : "");
    }

    /// <summary>Whether the "Make Default" checkbox is shown for this Value. Visible when this Value is
    /// already the default (so the user can un-set it) or when the Category has no default yet; hidden
    /// once a <i>different</i> Value in the same Category becomes the default — so only one default can
    /// ever be chosen, which is the requested "checking it hides Make Default for all other values in
    /// the category" behavior. Computed on demand from the parent map and re-signalled via
    /// <see cref="RefreshDefaultState"/> whenever any sibling changes.</summary>
    public bool ShowMakeDefault
    {
        get
        {
            string cur = _parent.GetDefaultValueForCategory(Category);
            return string.IsNullOrEmpty(cur) || string.Equals(cur, Value, StringComparison.Ordinal);
        }
    }

    /// <summary>Re-raises change notification for the computed <see cref="IsDefault"/> and
    /// <see cref="ShowMakeDefault"/> properties. Their backing state lives on the parent profile, so
    /// Fody can't auto-notify when a sibling flips the Category's default — the profile calls this on
    /// every node in the Category after a default change so each checkbox refreshes its checked state
    /// and visibility together.</summary>
    public void RefreshDefaultState()
    {
        ManuallyRaisePropertyChanged(nameof(IsDefault));
        ManuallyRaisePropertyChanged(nameof(ShowMakeDefault));
    }
}

/// <summary>Row VM for the Rules-tab "presets matching this rule node" list. One row per
/// (preset, gender, weight) slice whose descriptor set includes the selected tree node's
/// (Category, Value) — or any value in the Category for category-level selection.
/// <para><see cref="MeasurementsDisplay"/> is pre-formatted "name=value" for every
/// measurement referenced by any rule under the selected node, pulled from the profile's
/// measurement cache at this slice. Lets the user see at a glance which measurements
/// pushed the row past the rule's thresholds without flipping to the Match Presets tab.</para>
/// Clicking the row routes through <see cref="VM_BodyTypeProfileEditor.LoadRuleNodeMatchInViewerCommand"/>
/// which sets <see cref="VM_BodyTypeProfileEditor.SelectedPreset"/>/<see cref="VM_BodyTypeProfileEditor.PreviewWeight"/>/<see cref="VM_BodyTypeProfileEditor.PreviewGender"/>
/// so the viewer reloads the slice — same code path as the Match Presets tab.</summary>
public class VM_RuleNodeMatchRow : VM
{
    public VM_RuleNodeMatchRow(string presetLabel, Gender gender, int weight, string measurementsDisplay,
        RuleMatchDiffState diffState = RuleMatchDiffState.Unchanged)
    {
        PresetLabel = presetLabel ?? "";
        Gender = gender;
        Weight = weight;
        MeasurementsDisplay = measurementsDisplay ?? "";
        DiffState = diffState;
    }

    public string PresetLabel { get; }
    public Gender Gender { get; }
    public int Weight { get; }
    public string MeasurementsDisplay { get; }

    /// <summary>"Next closest match: {Value} ({gap}σ)" for the tree node's Category, or empty
    /// string when the Rules-tab "Show Closest Assignment" toggle is off, the Category has no
    /// scorable rival, or the slice has no cached measurements. Rendered beside
    /// <see cref="PrefixedDisplay"/>; an empty string collapses the TextBlock, so the row
    /// looks exactly as it did before the feature. Set at row construction — see
    /// <see cref="VM_BodyTypeProfileEditor.BuildClosestAssignmentSuffix"/>.</summary>
    public string ClosestAssignmentDisplay { get; init; } = "";

    /// <summary>How this slice changed relative to the temp-edit baseline. <see cref="RuleMatchDiffState.Unchanged"/>
    /// for the normal (non-temp-edit) list and for slices that conform both before and after the edit.
    /// Drives the green "+"/red "-" prefix (<see cref="PrefixedDisplay"/>) and the row's text color
    /// (via DataTriggers in the Rules-tab ListBox item template).</summary>
    public RuleMatchDiffState DiffState { get; }

    public string Display => $"{PresetLabel}  (W{Weight}, {Gender})";

    /// <summary>Diff prefix prepended to <see cref="PrefixedDisplay"/>: "+ " for a newly-conforming
    /// slice, "- " for one that no longer conforms, empty otherwise. Empty in the normal list so its
    /// rows render identically to before the temp-edit feature.</summary>
    public string DiffPrefix => DiffState switch
    {
        RuleMatchDiffState.Added => "+ ",
        RuleMatchDiffState.Removed => "- ",
        _ => "",
    };

    public string PrefixedDisplay => DiffPrefix + Display;
}

/// <summary>Whether a temp-edit preview row newly conforms, no longer conforms, or is unchanged
/// relative to the rule as it stood when "Temp Edits" was clicked. See
/// <see cref="VM_BodyTypeProfile.RefreshTempEditDiff"/>.</summary>
public enum RuleMatchDiffState
{
    /// <summary>Conforms both before and after the edit (or the list isn't in temp-edit mode).</summary>
    Unchanged = 0,
    /// <summary>Did not conform under the original rule, but conforms with the current edits (green "+").</summary>
    Added = 1,
    /// <summary>Conformed under the original rule, but no longer conforms with the current edits (red "-").</summary>
    Removed = 2,
}

