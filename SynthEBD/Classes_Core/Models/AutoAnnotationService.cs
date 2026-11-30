using System.IO;

namespace SynthEBD;

/// <summary>
/// Supplies the inputs <see cref="AutoAnnotationEngine"/> needs -- the body type's active profile and
/// each preset slot's cached measurements -- and runs it for the three on-demand consumers: the
/// BodySlides preset editor (when a preset is selected), the pre-patch step, and the BodySlides
/// menu's Descriptor Filter. Automatic assignments are never stored, so nothing here is kept in sync
/// in the background.
///
/// <para><b>Profiles</b> come from <see cref="LiveProfileProvider"/> when the Auto-Annotation editor is
/// alive (it holds unsaved rule edits), else from <see cref="Settings_OBody.BodyTypeProfiles"/>.</para>
///
/// <para><b>Measurements</b> come from <see cref="LiveCacheProvider"/> (the editor's in-memory cache)
/// when it has entries for the body type, else from the profile's on-disk measurement cache, loaded on
/// first use and reloaded when the file changes. Disk values are validated like the editor's own
/// hydrate: a value whose measurement fingerprint drifted is dropped, and an entry whose preset slider
/// hash no longer matches the preset is ignored (the preset was edited since it was measured).</para>
/// </summary>
public class AutoAnnotationService
{
    private readonly PatcherState _patcherState;
    private readonly SynthEBDPaths _paths;
    private readonly Logger _logger;
    private readonly object _diskCacheLock = new();
    private readonly Dictionary<string, DiskCache> _diskCaches = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lazy<BodyTypeSourceMeshes>? _sourceMeshes;
    private readonly object _installedLock = new();
    private readonly Dictionary<Gender, IReadOnlyList<string>> _installedByGender = new();

    public AutoAnnotationService(PatcherState patcherState, SynthEBDPaths paths, Logger logger, Lazy<BodyTypeSourceMeshes>? sourceMeshes = null)
    {
        _patcherState = patcherState;
        _paths = paths;
        _logger = logger;
        _sourceMeshes = sourceMeshes;
    }

    /// <summary>
    /// Works out which body types are installed, per gender, from the body meshes that win in the data folder
    /// (<see cref="BodyTypeSourceMeshes.FindInstalledBodyTypes"/>: the vanilla-path worn body, plus the UBE-path
    /// body for women). Reads NIFs the first time, so call it off the UI thread; later calls return at once.
    /// <see cref="ResolveProfile"/> only reads what this found, so call it before resolving a shared preset.
    /// </summary>
    public void WarmInstalledBodies()
    {
        foreach (var gender in new[] { Gender.Female, Gender.Male })
        {
            lock (_installedLock)
            {
                if (_installedByGender.ContainsKey(gender)) continue;
            }
            IReadOnlyList<string> found = Array.Empty<string>();
            try
            {
                found = _sourceMeshes?.Value.FindInstalledBodyTypes(gender) ?? Array.Empty<string>();
            }
            catch (Exception ex)
            {
                _logger.LogError("Auto-Annotation: could not work out the installed " + gender + " body: " + ex.Message);
            }
            lock (_installedLock) _installedByGender[gender] = found;
        }
    }

    /// <summary>The body types <see cref="WarmInstalledBodies"/> found for <paramref name="gender"/>; empty when it
    /// hasn't run or found none.</summary>
    public IReadOnlyList<string> GetInstalledBodyTypes(Gender gender)
    {
        lock (_installedLock)
        {
            return _installedByGender.TryGetValue(gender, out var found) ? found : Array.Empty<string>();
        }
    }

    /// <summary>One slot's cached measurements.</summary>
    public sealed class SlotMeasurements
    {
        public Dictionary<string, float> Values { get; } = new(StringComparer.Ordinal);
        /// <summary>Every measurement the entry carries, including failed ones.</summary>
        public HashSet<string> Known { get; } = new(StringComparer.Ordinal);
        public string PresetSliderHash { get; set; } = "";
    }

    /// <summary>Returns the live (possibly unsaved) profile for a body type, or null when the
    /// Auto-Annotation editor has none. Wired by the OBody settings VM.</summary>
    public Func<string, BodyTypeProfile?>? LiveProfileProvider { get; set; }

    /// <summary>Returns a lookup into the editor's in-memory measurement cache for a body type, or null
    /// when it has none loaded. Wired by the OBody settings VM.</summary>
    public Func<string, Func<(string PresetLabel, Gender Gender, int Weight), SlotMeasurements?>?>? LiveCacheProvider { get; set; }

    /// <summary>
    /// The active profile whose rules label <paramref name="preset"/>, or null.
    /// <para>A preset with one body type uses that body type's profile. A preset shared by several
    /// (<see cref="BodySlideSetting.CompatibleBodyTypes"/>) uses the one installed for <paramref name="gender"/>
    /// (<see cref="GetInstalledBodyTypes"/>), because the preset is worn on that body. When that installed body
    /// type has no profile, the preset gets no automatic labels: another body type's rules were measured on a
    /// different mesh. When none of the preset's body types is known to be installed, the main one
    /// (<see cref="BodySlideSetting.SliderGroup"/>) is used, else the first of the others that has a profile.</para>
    /// </summary>
    public BodyTypeProfile? ResolveProfile(BodySlideSetting? preset, bool useLiveSources = true, Gender? gender = null)
    {
        var bodyTypes = preset?.GetAllBodyTypes() ?? new List<string>();
        if (bodyTypes.Count == 0) return null;
        if (bodyTypes.Count == 1) return ProfileForBodyType(bodyTypes[0], useLiveSources);

        var installed = GetInstalledBodyTypes(gender ?? GenderOfBodyType(bodyTypes[0]));
        var worn = bodyTypes.FirstOrDefault(b => installed.Contains(b, StringComparer.OrdinalIgnoreCase));
        if (worn != null) return ProfileForBodyType(worn, useLiveSources);

        foreach (var bodyType in bodyTypes)
        {
            var profile = ProfileForBodyType(bodyType, useLiveSources);
            if (profile != null) return profile;
        }
        return null;
    }

    /// <summary>The registry gender of <paramref name="bodyType"/>; Female when it isn't in the registry.</summary>
    private Gender GenderOfBodyType(string bodyType)
        => _patcherState.OBodySettings?.BodyTypeRegistry?
               .FirstOrDefault(e => e != null && string.Equals(e.Name, bodyType, StringComparison.OrdinalIgnoreCase))?.Gender
           ?? Gender.Female;

    /// <summary>The active profile for <paramref name="bodyType"/>: the live one when the Auto-Annotation editor has
    /// it and <paramref name="useLiveSources"/>, else the one in the OBody settings. Null when there is none.</summary>
    public BodyTypeProfile? ProfileForBodyType(string? bodyType, bool useLiveSources = true)
    {
        if (string.IsNullOrWhiteSpace(bodyType)) return null;
        try
        {
            var live = useLiveSources ? LiveProfileProvider?.Invoke(bodyType) : null;
            if (live != null) return live;
        }
        catch (Exception ex)
        {
            _logger.LogError("Auto-Annotation: could not read the live profile for " + bodyType + ": " + ex.Message);
        }
        return _patcherState.OBodySettings?.BodyTypeProfiles?
            .FirstOrDefault(p => p != null && string.Equals(p.BodyTypeName, bodyType, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Automatic descriptors for every weight slot of <paramref name="preset"/>, keyed by slot weight.
    /// Empty when the preset has no profile, or Auto-Annotation is turned off. May load the measurement
    /// cache from disk on first use. <paramref name="useLiveSources"/> = false reads only saved state
    /// (settings profiles and disk caches), never the editor's view models -- required off the UI thread.
    /// </summary>
    public Dictionary<int, AutoAnnotationEngine.SlotResult> DeriveForPreset(BodySlideSetting preset, Gender gender, BodyTypeProfile? profile = null, bool useLiveSources = true)
    {
        var output = new Dictionary<int, AutoAnnotationEngine.SlotResult>();
        if (preset?.BodyShapeDescriptorsByWeight == null) return output;
        if (_patcherState.OBodySettings != null && !_patcherState.OBodySettings.AutoApplyMissingAnnotations) return output;
        profile ??= ResolveProfile(preset, useLiveSources, gender);
        if (profile == null) return output;

        var cache = useLiveSources ? GetCache(profile) : GetDiskCache(profile);
        string sliderHash = MeasurementCacheStore.ComputePresetSliderHash(preset);
        foreach (var weight in preset.BodyShapeDescriptorsByWeight.Keys)
        {
            SlotMeasurements? slot = null;
            var entry = cache?.Invoke((preset.Label ?? "", gender, weight));
            if (entry != null
                && (string.IsNullOrEmpty(entry.PresetSliderHash) || string.Equals(entry.PresetSliderHash, sliderHash, StringComparison.Ordinal)))
            {
                slot = entry;
            }
            output[weight] = AutoAnnotationEngine.DeriveForSlot(profile, preset, gender, weight,
                slot?.Values, slot?.Known);
        }
        return output;
    }

    /// <summary>
    /// Pre-patch step: writes every preset's automatic descriptors into its own slots as
    /// <see cref="BodyShapeAnnotationSource.Classifier"/> entries, after removing any non-Manual entry.
    /// Callers must pass the patcher's working copies, never the settings the UI edits.
    /// Returns the number of descriptors added.
    /// </summary>
    public int ApplyToPresetCopies(IEnumerable<BodySlideSetting> presets, Gender gender)
    {
        WarmInstalledBodies(); // shared presets are labelled by the installed body's rules
        int added = 0;
        foreach (var preset in presets ?? Enumerable.Empty<BodySlideSetting>())
        {
            if (preset?.BodyShapeDescriptorsByWeight == null) continue;
            preset.StripNonManualDescriptors();
            foreach (var (weight, result) in DeriveForPreset(preset, gender, useLiveSources: false))
            {
                if (!preset.BodyShapeDescriptorsByWeight.TryGetValue(weight, out var slot) || slot == null) continue;
                foreach (var d in result.Descriptors)
                {
                    if (slot.Add(new AnnotatedDescriptorSignature(d, BodyShapeAnnotationSource.Classifier))) added++;
                }
            }
        }
        return added;
    }

    /// <summary>The union across all slots of <paramref name="preset"/>'s stored Manual descriptors and
    /// its automatic ones -- what the patcher will see. Used by the BodySlides menu's Descriptor Filter
    /// and "remove unannotated". Pass a <paramref name="profile"/> resolved on the UI thread and
    /// <paramref name="useLiveSources"/> = false when calling from a background thread.</summary>
    public HashSet<BodyShapeDescriptor.LabelSignature> GetEffectiveDescriptorUnion(BodySlideSetting preset, Gender gender, BodyTypeProfile? profile = null, bool useLiveSources = true)
    {
        var result = new HashSet<BodyShapeDescriptor.LabelSignature>();
        foreach (var d in preset.EnumerateAllDescriptors())
        {
            if (d != null && d.Source == BodyShapeAnnotationSource.Manual) result.Add(d.ToLabelSignature());
        }
        foreach (var slot in DeriveForPreset(preset, gender, profile, useLiveSources).Values)
        {
            result.UnionWith(slot.Descriptors);
        }
        return result;
    }

    /// <summary>Loads <paramref name="profile"/>'s on-disk measurement cache if it isn't loaded yet (or
    /// changed on disk). Safe off the UI thread; lets a UI caller do the slow part in the background and
    /// then derive on the UI thread, where the editor's live cache may be read.</summary>
    public void WarmDiskCache(BodyTypeProfile? profile)
    {
        if (profile != null) LoadDiskCache(profile);
    }

    /// <summary>True when the Auto-Annotation editor holds <paramref name="profile"/>'s measurements in
    /// memory, so the cache file needn't be loaded. UI thread only.</summary>
    public bool HasLiveCache(BodyTypeProfile? profile)
        => profile != null && LiveCacheProvider?.Invoke(profile.BodyTypeName) != null;

    /// <summary>Forgets the loaded disk caches, e.g. after the editor wrote a cache file.</summary>
    public void InvalidateDiskCaches()
    {
        lock (_diskCacheLock) _diskCaches.Clear();
    }

    private Func<(string PresetLabel, Gender Gender, int Weight), SlotMeasurements?>? GetCache(BodyTypeProfile profile)
    {
        try
        {
            var live = LiveCacheProvider?.Invoke(profile.BodyTypeName);
            if (live != null) return live;
        }
        catch (Exception ex)
        {
            _logger.LogError("Auto-Annotation: could not read the editor's measurement cache: " + ex.Message);
        }
        return GetDiskCache(profile);
    }

    private sealed class DiskCache
    {
        public string Path = "";
        public DateTime LastWriteUtc;
        public string FingerprintKey = "";
        public Dictionary<(string PresetLabel, Gender Gender, int Weight), SlotMeasurements> Entries = new();
    }

    private Func<(string PresetLabel, Gender Gender, int Weight), SlotMeasurements?>? GetDiskCache(BodyTypeProfile profile)
    {
        var entries = LoadDiskCache(profile);
        if (entries == null) return null;
        return key => entries.TryGetValue(key, out var slot) ? slot : null;
    }

    private Dictionary<(string PresetLabel, Gender Gender, int Weight), SlotMeasurements>? LoadDiskCache(BodyTypeProfile profile)
    {
        if (profile == null || string.IsNullOrEmpty(profile.Id) || string.IsNullOrWhiteSpace(profile.BodyTypeName)) return null;
        if (profile.Measurements == null || profile.Measurements.Count == 0) return null;

        string? path = ResolveCacheFilePath(_paths.MeasurementCacheDirPath, profile);
        if (path == null) return null;

        var currentFps = MeasurementCacheStore.ComputeAllMeasurementFingerprints(profile.Measurements, profile.KeyVertices, profile.Regions);
        string fpKey = string.Join(";", currentFps.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => kv.Key + "=" + kv.Value));
        DateTime lastWrite = File.GetLastWriteTimeUtc(path);

        lock (_diskCacheLock)
        {
            if (_diskCaches.TryGetValue(profile.BodyTypeName, out var existing)
                && existing.Path == path && existing.LastWriteUtc == lastWrite && existing.FingerprintKey == fpKey)
            {
                return existing.Entries;
            }

            var loaded = new DiskCache { Path = path, LastWriteUtc = lastWrite, FingerprintKey = fpKey };
            loaded.Entries = ReadCacheEntries(path, profile, _logger.LogMessage);
            _diskCaches[profile.BodyTypeName] = loaded;
            _logger.LogMessage($"Auto-Annotation: loaded {loaded.Entries.Count} cached measurement slices for {profile.BodyTypeName} from {path}.");
            return loaded.Entries;
        }
    }

    /// <summary>The measurement cache file <paramref name="cacheOwner"/> reads (named after its Name, body type and
    /// Id; the legacy Id-only name as a fallback), or null when neither exists.</summary>
    public static string? ResolveCacheFilePath(string cacheDir, BodyTypeProfile cacheOwner)
    {
        if (cacheOwner == null || string.IsNullOrEmpty(cacheOwner.Id)) return null;
        string path = System.IO.Path.Combine(cacheDir, MeasurementCacheStore.FilenameFor(cacheOwner.Name, cacheOwner.BodyTypeName, cacheOwner.Id));
        if (File.Exists(path)) return path;
        string legacy = System.IO.Path.Combine(cacheDir, MeasurementCacheStore.LegacyFilenameFor(cacheOwner.Id));
        return File.Exists(legacy) ? legacy : null;
    }

    /// <summary>
    /// Reads the cache file at <paramref name="path"/> for <paramref name="profile"/>'s body type, keeping only
    /// values whose fingerprint matches <paramref name="profile"/>'s current definitions (the editor's hydrate
    /// rule). The profile need not be the one that wrote the file: a rule file under review is validated against
    /// the cache of the file it was copied from, and any measurement it redefined simply drops out.
    /// </summary>
    public static Dictionary<(string PresetLabel, Gender Gender, int Weight), SlotMeasurements> ReadCacheEntries(
        string path, BodyTypeProfile profile, Action<string>? log)
    {
        var entries = new Dictionary<(string PresetLabel, Gender Gender, int Weight), SlotMeasurements>();
        if (profile == null || string.IsNullOrWhiteSpace(profile.BodyTypeName)) return entries;
        var currentFps = MeasurementCacheStore.ComputeAllMeasurementFingerprints(profile.Measurements, profile.KeyVertices, profile.Regions);
        var data = MeasurementCacheStore.Load(path, log);
        if (data?.MeshSnapshots == null
            || !data.MeshSnapshots.TryGetValue(profile.BodyTypeName.Trim(), out var snapshot)
            || snapshot?.Entries == null)
        {
            return entries;
        }
        foreach (var entry in snapshot.Entries)
        {
            if (entry?.Measurements == null) continue;
            var slot = new SlotMeasurements { PresetSliderHash = entry.PresetSliderHash ?? "" };
            foreach (var (name, cached) in entry.Measurements)
            {
                if (cached == null) continue;
                if (!currentFps.TryGetValue(name, out var fp) || !string.Equals(cached.Fp ?? "", fp, StringComparison.Ordinal)) continue;
                slot.Known.Add(name);
                if (cached.Value.HasValue) slot.Values[name] = cached.Value.Value;
            }
            entries[entry.MakeKey()] = slot;
        }
        return entries;
    }
}
