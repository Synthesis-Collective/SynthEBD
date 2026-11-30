using Mutagen.Bethesda.Plugins;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Xml.Linq;

namespace SynthEBD;

public enum AutoBodySelectionMode
{
    INI,
    JSON
}

public enum OBodySelectionMode
{
    Native,
    Script
}

public class Settings_OBody
{
    public int SchemaVersion { get; set; } = 0; // bumped to 1 once BodySlideSettingMigrator has run
    public List<int> DefaultWeightSlots { get; set; } = new() { 0, 25, 50, 75, 100 };
    public List<BodySlideSetting> BodySlidesMale { get; set; } = new();
    public List<BodySlideSetting> BodySlidesFemale { get; set; } = new();
    // Persistence shape changed in 2026: previously a flat HashSet<BodyShapeDescriptor> where
    // CategoryDescription was duplicated across every value of the same category. Now grouped
    // into shells with one CategoryDescription per category. The JsonConverter handles the
    // legacy flat shape on load, so old OBodySettings.json files keep loading.
    [JsonConverter(typeof(BodyShapeDescriptorShellListConverter))]
    public List<BodyShapeDescriptorShell> TemplateDescriptors { get; set; } = new()
    {
        new BodyShapeDescriptorShell
        {
            Category = "Build",
            Descriptors = new()
            {
                new BodyShapeDescriptor { ID = new() { Category = "Build", Value = "Slight" } },
                new BodyShapeDescriptor { ID = new() { Category = "Build", Value = "Medium" } },
                new BodyShapeDescriptor { ID = new() { Category = "Build", Value = "Curvy" } },
                new BodyShapeDescriptor { ID = new() { Category = "Build", Value = "Chubby" } },
                new BodyShapeDescriptor { ID = new() { Category = "Build", Value = "Athletic" } },
                new BodyShapeDescriptor { ID = new() { Category = "Build", Value = "Powerful" } },
                new BodyShapeDescriptor { ID = new() { Category = "Build", Value = "Exaggerated" } },
            },
        },
        new BodyShapeDescriptorShell
        {
            Category = "Chest",
            Descriptors = new()
            {
                new BodyShapeDescriptor { ID = new() { Category = "Chest", Value = "Petite" } },
                new BodyShapeDescriptor { ID = new() { Category = "Chest", Value = "Medium" } },
                new BodyShapeDescriptor { ID = new() { Category = "Chest", Value = "Busty" } },
            },
        },
    };

    public HashSet<AttributeGroup> AttributeGroups { get; set; } = new();

    /// <summary>
    /// User overrides for SliderCategories.xml lookup, keyed by body-type name (e.g. "CBBE").
    /// When set and the file exists, takes precedence over the shipped fallback in InternalData/SliderCatalogs/.
    /// Stage 4: feeds <see cref="BodySlideGroupClassifier"/>.
    /// </summary>
    public Dictionary<string, string> SliderCatalogOverridePaths { get; set; } = new();

    /// <summary>
    /// User-editable family relationships between body types. Key is the canonical body type the user
    /// prefers; value is the set of alias names that should resolve to that key during classification.
    /// Example: {"CBBE": ["3BA", "3BBB", "CBAdvanced"]}.
    /// Stage 4: consumed by <see cref="BodySlideGroupClassifier"/>.
    /// </summary>
    public Dictionary<string, HashSet<string>> BodyTypeFamilyCompatibility { get; set; } = new();

    /// <summary>
    /// User-extensible catalog of parent body types (e.g. CBBE, CBBE 3BA, BHUNP, HIMBO). Each entry
    /// describes identity fingerprints (files whose existence proves the body is installed) and
    /// ShapeData subfolders (whose OSD/BSD files define the body's slider set at load time).
    /// Shipped defaults are merged in from InternalData/SliderCatalogs/BodyTypeRegistry.json on
    /// first load; user edits set <see cref="BodyTypeRegistryEntry.IsUserDefined"/> so they survive
    /// future shipped-defaults churn. Feeds <see cref="BodySlideGroupClassifier"/> (slider-only
    /// subset match) and <see cref="VM_CharacterViewer"/> OSD linkage.
    /// </summary>
    public List<BodyTypeRegistryEntry> BodyTypeRegistry { get; set; } = new();

    /// <summary>
    /// Auto-Annotation profiles of the <b>active</b> rule file for each body type -- a runtime
    /// view, not persisted here. The source of truth is the <see cref="BodyTypeRuleSet"/> files in
    /// <c>Body Type Rules\</c>; <see cref="SettingsIO_BodyTypeRules.ApplyActiveRuleSetViews"/> fills
    /// this at load, the Auto-Annotation editor dumps into it, and
    /// <see cref="SettingsIO_BodyTypeRules.SaveRuleSets"/> folds it back into the files. At most one
    /// profile per body type. Empty = classifier no-ops.
    /// </summary>
    [JsonIgnore]
    public List<BodyTypeProfile> BodyTypeProfiles { get; set; } = new();

    public bool bUseVerboseScripts { get; set; } = false;
    public OBodySelectionMode OBodySelectionMode { get; set; } = OBodySelectionMode.Native;
    public AutoBodySelectionMode AutoBodySelectionMode { get; set; } = AutoBodySelectionMode.INI;
    /// <summary>A released build's Label by Sliders rules, keyed by body type. Read only so they can be
    /// converted into Slider-condition rules in the body type rule files
    /// (<see cref="SettingsIO_BodyTypeRules.FoldLegacyOBodySliderRules(Settings_OBody, List{BodyTypeRuleSet})"/>);
    /// never written back.</summary>
    [JsonProperty("BodySlideClassificationRules")]
    public Dictionary<string, SliderClassificationRulesByBodyType>? LegacyBodySlideClassificationRules { get; set; }
    public bool ShouldSerializeLegacyBodySlideClassificationRules() => false;

    /// <summary>Active rule file per body type: body type name → <see cref="BodyTypeRuleSet.FileName"/>
    /// (case-insensitive). Set by the Misc menu's per-body-type combobox. A body type with no entry,
    /// or whose entry names a file that no longer exists, falls back to the first file for that body
    /// type by display name.</summary>
    public Dictionary<string, string> SelectedRuleFileByBodyType { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The user's Label-then-suggest verdicts (worklist / annotation queue / annotation
    /// table), each tagged with its <see cref="PresetAnnotation.BodyTypeName"/>. Kept here rather than
    /// in the rule files because they are the user's own judgments, and kept separate from the presets'
    /// descriptors: they only become real Manual descriptors when the user runs "Apply to Presets"
    /// (<see cref="PresetAnnotationApplier"/>).</summary>
    public List<PresetAnnotation> PresetAnnotations { get; set; } = new();

    /// <summary>Label-then-suggest UI preferences per body type (see <see cref="AnnotatorPreferences"/>).</summary>
    public Dictionary<string, AnnotatorPreferences> AnnotatorPrefsByBodyType { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Descriptor definitions the user declined to import from a rule file, as
    /// <see cref="BodyTypeRuleSet.DeclineKey"/> strings, so the import prompt isn't repeated every
    /// launch. Scoped to the file name: the same descriptor arriving in a different file asks again.</summary>
    public HashSet<string> DeclinedDescriptorImports { get; set; } = new(StringComparer.Ordinal);

    public bool AutoApplyMissingAnnotations { get; set; } = true;

    public bool OBodyEnableMultipleAssignments { get; set; } = false;

    /// <summary>
    /// Per-weight-slot preview NPCs for the 3D Character Viewer hosted inside the BodySlide
    /// detail pane. New field; no migration required (defaults to empty, populated lazily).
    /// </summary>
    public OBodyPreviewNpcSettings PreviewNpcs { get; set; } = new();

    /// <summary>
    /// Body type most recently selected in the Auto-Annotation editor, so the editor reopens on
    /// it next session instead of the first body type (or the installed-body auto-detection result).
    /// Stored by body type rather than profile Id because the profile shown for a body type depends
    /// on which rule file is active. Empty = never selected.
    /// </summary>
    public string LastSelectedMeasurementBodyType { get; set; } = "";

    /// <summary>
    /// Render-resolution multiplier for the Auto-Annotation image-grid windows (Show Spread, the
    /// annotation Panel, Show Sample): 1 = 240x432 per image, 2 = 480x864, 3 = 720x1296. Shared by
    /// all three windows and changed from any of their Resolution pickers.
    /// </summary>
    public int ThumbnailResolutionScale { get; set; } = 2;

    /// <summary>
    /// BodySlide Compare window skin mapping: body type -> the body type whose skin it renders with
    /// (e.g. "CBBE" -> "CBBE 3BA", "Unified UNP" -> "BHUNP"), for bodies that share a UV layout. Keys
    /// absent = the body type's own skin. Followed as a chain; set from the Compare panes' Skin picker.
    /// </summary>
    public Dictionary<string, string> CompareSkinSourceByBodyType { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// BodySlide Compare window skin mapping to a mod: body type -> the folder name of an installed mod
    /// (MO2 mods folder / Vortex staging folder) whose textures the body renders with, for a compatible
    /// skin that ships separately from the body. Takes precedence over
    /// <see cref="CompareSkinSourceByBodyType"/> for the same key; setting one clears the other.
    /// </summary>
    public Dictionary<string, string> CompareSkinModByBodyType { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonIgnore]
    public HashSet<string> CurrentlyExistingBodySlides { get; set; } = new();

    /// <summary>Parses one <c>&lt;SetSlider value="..."&gt;</c> attribute.
    /// <para><b>Float, and invariant culture, both deliberately.</b> BodySlide writes fractional
    /// values routinely ("26.282051") and always with a '.' decimal separator. This used to be
    /// <c>int.TryParse</c>, which returns false for anything with a decimal point -- the whole
    /// SetSlider was then skipped and the slider silently stayed at 0, mangling ~20% of installed
    /// presets for both the measurement pipeline and the 3D preview. Parsing with the *current*
    /// culture would reintroduce exactly that silent drop on comma-decimal locales, so the culture
    /// is pinned. Out-of-range values (200, -160) parse fine and are applied literally, matching
    /// the deformer -- see <c>SLIDER_FIDELITY_PLAN.md</c> before changing that.</para></summary>
    public static bool TryParseSliderValue(string raw, out float value)
    {
        // Non-finite values are rejected rather than stored: "NaN" / "Infinity" satisfy
        // float.TryParse (int.TryParse did not), and a NaN slider value propagates through the
        // deformer into every vertex that slider touches, silently corrupting the whole mesh.
        if (float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && float.IsFinite(value))
        {
            return true;
        }

        value = 0f;
        return false;
    }

    public void ImportBodySlides(string gameDataFolder, Logger logger, BodySlideGroupClassifier classifier = null)
    {
        logger.LogStartupEventStart("Detecting currently installed BodySlides");

        // Gender lookup for the <Group>-tag fallback below. Derived inline from the registry --
        // there is no separate Male/FemaleSliderGroups list anymore. First entry wins on duplicate names.
        var registryGenderByName = new Dictionary<string, Gender>(StringComparer.OrdinalIgnoreCase);
        if (BodyTypeRegistry != null)
        {
            foreach (var entry in BodyTypeRegistry)
            {
                if (entry == null || string.IsNullOrWhiteSpace(entry.Name)) continue;
                if (!registryGenderByName.ContainsKey(entry.Name))
                {
                    registryGenderByName[entry.Name] = entry.Gender;
                }
            }
        }

        CurrentlyExistingBodySlides.Clear();
        List<BodySlideSetting> currentBodySlides = new List<BodySlideSetting>();
        string loadFolder = System.IO.Path.Join(gameDataFolder, "CalienteTools\\BodySlide\\SliderPresets");
        if (System.IO.Directory.Exists(loadFolder))
        {
            var xmlFilePaths = System.IO.Directory.GetFiles(loadFolder, "*.xml");
            foreach (var xmlFilePath in xmlFilePaths)
            {
                try
                {
                    XDocument presetFile = XDocument.Load(xmlFilePath);
                    var presets = presetFile.Element("SliderPresets");
                    if (presets == null) { continue; }

                    foreach (var preset in presets.Elements())
                    {
                        var presetName = preset.Attribute("name").Value.ToString();
                        CurrentlyExistingBodySlides.Add(presetName);

                        // Slider-only classification (no preset-author metadata).
                        var presetSliderNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var ss in preset.Elements("SetSlider"))
                        {
                            var sn = ss.Attribute("name");
                            if (sn != null && !string.IsNullOrEmpty(sn.Value)) presetSliderNames.Add(sn.Value);
                        }

                        BodySlideClassification classification = classifier?.Classify(presetName, presetSliderNames);
                        string groupName = classification?.BodyType ?? "Unknown";
                        Gender gender = classification?.Gender ?? Gender.Female;

                        // Last-ditch <Group>-tag fallback: only used to refine *gender* when the
                        // slider catalog couldn't host the preset (so groupName stayed "Unknown").
                        // The body-type name from these tags is intentionally discarded -- preset
                        // authors set them sloppily and we can no longer trust them for routing.
                        if (groupName == "Unknown")
                        {
                            foreach (var group in preset.Elements("Group"))
                            {
                                var tagName = group.Attribute("name")?.Value;
                                if (string.IsNullOrEmpty(tagName)) continue;
                                if (registryGenderByName.TryGetValue(tagName, out var registryGender))
                                {
                                    gender = registryGender;
                                    break;
                                }
                            }
                        }

                        currentBodySlides = gender == Gender.Male ? BodySlidesMale : BodySlidesFemale;

                        BodySlideSetting currentPreset = currentBodySlides.FirstOrDefault(x => x.ReferencedBodySlide == presetName);

                        if (currentPreset == null)
                        {
                            BodySlideSetting newPreset = new BodySlideSetting();
                            newPreset.Label = presetName;
                            newPreset.ReferencedBodySlide = presetName;

                            if (newPreset.Label.Contains("Zero for OBody", StringComparison.OrdinalIgnoreCase) ||
                                newPreset.Label.Contains("Zeroed Sliders", StringComparison.OrdinalIgnoreCase) ||
                                newPreset.Label.Contains("Clothes", StringComparison.OrdinalIgnoreCase) ||
                                newPreset.Label.Contains("Clothed", StringComparison.OrdinalIgnoreCase) ||
                                newPreset.Label.Contains("Clothing", StringComparison.OrdinalIgnoreCase) ||
                                newPreset.Label.Contains("Outfit", StringComparison.OrdinalIgnoreCase) ||
                                newPreset.Label.Contains("Armor", StringComparison.OrdinalIgnoreCase) ||
                                newPreset.Label.Contains("Armour", StringComparison.OrdinalIgnoreCase) ||
                                newPreset.Label.Contains("Refit ", StringComparison.OrdinalIgnoreCase))
                            {
                                newPreset.AllowRandom = false;
                                newPreset.HideInMenu = true;
                            }

                            currentBodySlides.Add(newPreset);
                            currentPreset = newPreset;
                        }

                        currentPreset.SliderGroup = groupName;
                        currentPreset.CompatibleBodyTypes = classification?.CompatibleBodyTypes?.ToList() ?? new List<string>();
                        // Slider values below are applied file by file, so a preset defined in
                        // several files ends up with the last file's values: record that file.
                        currentPreset.SourceXmlPath = xmlFilePath;

                        var sliders = preset.Elements("SetSlider");
                        foreach (var slider in sliders)
                        {
                            var sliderName = slider.Attribute("name");
                            var size = slider.Attribute("size");
                            var value = slider.Attribute("value");

                            if (sliderName != null && size != null && value != null
                                && TryParseSliderValue(value.Value, out float sliderValue))
                            {
                                BodySlideSlider currentSlider;
                                if (currentPreset.SliderValues.ContainsKey(sliderName.Value))
                                {
                                    currentSlider = currentPreset.SliderValues[sliderName.Value];
                                }
                                else
                                {
                                    currentSlider = new() { SliderName = sliderName.Value };
                                    currentPreset.SliderValues.Add(sliderName.Value, currentSlider);
                                }
                                
                                if (size.Value.Equals("big", StringComparison.OrdinalIgnoreCase))
                                {
                                    currentSlider.Big = sliderValue;
                                }
                                else if (size.Value.Equals("small", StringComparison.OrdinalIgnoreCase))
                                {
                                    currentSlider.Small = sliderValue;
                                }
                            }
                        }
                    }
                }
                catch
                {
                    logger.LogError("Warning: failed to read BodySlide XML file: " + xmlFilePath + ". This file may be corrupted or incorrectly formatted.");
                }
            }
        }
        logger.LogStartupEventEnd("Detecting currently installed BodySlides");
    }
}

[DebuggerDisplay("{Label}")]
public class BodySlideSetting : IProbabilityWeighted, IBodyShapeRuleCandidate
{
    public string Label { get; set; } = "";
    public string ReferencedBodySlide { get; set; } = "";
    public string Notes { get; set; } = "";

    /// <summary>
    /// Per-weight descriptors. Keys are integer weight slots (0-100). Default install slots are 0/25/50/75/100.
    /// Source of truth for descriptors after schema v1.
    /// </summary>
    public Dictionary<int, HashSet<AnnotatedDescriptorSignature>> BodyShapeDescriptorsByWeight { get; set; }
        = new()
        {
            { 0, new() },
            { 25, new() },
            { 50, new() },
            { 75, new() },
            { 100, new() },
        };

    /// <summary>
    /// Default weight slots the user has explicitly removed from this preset.
    /// Tracked so the migrator/UI can preserve the deletion across reloads.
    /// </summary>
    public HashSet<int> RemovedDefaultWeightSlots { get; set; } = new();

    /// <summary>
    /// Categories the user has taken over from Auto-Annotation, per weight slot. A category listed
    /// here (or holding any Manual descriptor in that slot) is never assigned automatically there,
    /// even when the user left it empty -- that is how "manually set to nothing" is recorded, since
    /// only Manual descriptors are stored. See <see cref="AutoAnnotationEngine"/>.
    /// </summary>
    public Dictionary<int, HashSet<string>> ManualCategoriesByWeight { get; set; } = new();
    public bool ShouldSerializeManualCategoriesByWeight() => ManualCategoriesByWeight != null && ManualCategoriesByWeight.Values.Any(v => v != null && v.Count > 0);

    /// <summary>
    /// Legacy backing field. Captured by Newtonsoft when reading pre-v1 settings files;
    /// the migrator drains this into <see cref="BodyShapeDescriptorsByWeight"/>.
    /// Marked NeverSerialize so freshly written files only contain the new shape.
    /// </summary>
    [JsonProperty("BodyShapeDescriptors", NullValueHandling = NullValueHandling.Ignore, DefaultValueHandling = DefaultValueHandling.Ignore)]
    public HashSet<AnnotatedDescriptorSignature> LegacyBodyShapeDescriptors { get; set; } = null;

    public bool ShouldSerializeLegacyBodyShapeDescriptors() => false;

    public HashSet<FormKey> AllowedRaces { get; set; } = new();
    public HashSet<FormKey> DisallowedRaces { get; set; } = new();
    public HashSet<string> AllowedRaceGroupings { get; set; } = new();
    public HashSet<string> DisallowedRaceGroupings { get; set; } = new();
    public HashSet<NPCAttribute> AllowedAttributes { get; set; } = new(); // keeping as array to allow deserialization of original zEBD settings files
    public HashSet<NPCAttribute> DisallowedAttributes { get; set; } = new();
    public bool AllowUnique { get; set; } = true;
    public bool AllowNonUnique { get; set; } = true;
    public bool AllowRandom { get; set; } = true;
    public double ProbabilityWeighting { get; set; } = 1;
    public List<AttributeWeightModifier> ProbabilityWeightModifiers { get; set; } = new();
    public bool ShouldSerializeProbabilityWeightModifiers() => ProbabilityWeightModifiers.Count > 0;
    public NPCWeightRange WeightRange { get; set; } = new();
    public bool HideInMenu { get; set; } = false;
    [JsonIgnore]
    public BodyShapeAnnotationState AnnotationState { get; set; } = BodyShapeAnnotationState.None;

    // Per-NPC ForceIf match counts live in NPCInfo.ForceIfMatches (R19), NOT here: presets are shared
    // settings-owned objects, so per-NPC scratch on them would block parallel selection.

    /// <summary>BodySlide presets validate only the descriptors annotated at the NPC's weight slot, so per-weight presets aren't spuriously rejected by rules that only apply to the other slot.</summary>
    public HashSet<BodyShapeDescriptor.LabelSignature> GetDescriptorsForValidation(float npcWeight) => new(PerWeightDescriptorLookup.GetDescriptorsForWeight(this, npcWeight));

    [JsonIgnore]
    public string SliderGroup { get; set; }

    /// <summary>
    /// Every body type this preset fits as well as <see cref="SliderGroup"/> does (see
    /// <see cref="BodySlideClassification.CompatibleBodyTypes"/>), <see cref="SliderGroup"/> included. Set with
    /// it at classification time. A preset shared this way is listed, measured and annotated under each of these
    /// body types; <see cref="SliderGroup"/> stays the main one, used where a single body type is needed and no
    /// other one is known.
    /// </summary>
    [JsonIgnore]
    public List<string> CompatibleBodyTypes { get; set; } = new();

    /// <summary>True when <paramref name="bodyType"/> is <see cref="SliderGroup"/> or one of
    /// <see cref="CompatibleBodyTypes"/> (case-insensitive).</summary>
    public bool FitsBodyType(string? bodyType)
    {
        if (string.IsNullOrWhiteSpace(bodyType)) return false;
        if (string.Equals(SliderGroup, bodyType, StringComparison.OrdinalIgnoreCase)) return true;
        return CompatibleBodyTypes != null
            && CompatibleBodyTypes.Any(b => string.Equals(b, bodyType, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary><see cref="SliderGroup"/> followed by the rest of <see cref="CompatibleBodyTypes"/>, without blanks or
    /// duplicates: every body type the preset is listed under.</summary>
    public List<string> GetAllBodyTypes()
    {
        var result = new List<string>();
        void Add(string? b)
        {
            if (!string.IsNullOrWhiteSpace(b) && !result.Contains(b, StringComparer.OrdinalIgnoreCase)) result.Add(b);
        }
        Add(SliderGroup);
        foreach (var b in CompatibleBodyTypes ?? new List<string>()) Add(b);
        return result;
    }

    /// <summary>
    /// This preset as seen by <paramref name="bodyType"/>: a shallow copy whose <see cref="SliderGroup"/> is
    /// <paramref name="bodyType"/> when the preset is shared with it (<see cref="FitsBodyType"/>) but has another
    /// main body type, else this instance. Lets code that deforms or evaluates under one body type (a profile
    /// scan, the profile editor preview) use that body's slider data for a shared preset. The copy shares every
    /// collection with this preset, so it is for reading only.
    /// </summary>
    public BodySlideSetting AsBodyType(string? bodyType)
    {
        if (string.IsNullOrWhiteSpace(bodyType)
            || string.Equals(SliderGroup, bodyType, StringComparison.OrdinalIgnoreCase)
            || !FitsBodyType(bodyType))
        {
            return this;
        }
        var copy = (BodySlideSetting)MemberwiseClone();
        copy.SliderGroup = bodyType.Trim();
        return copy;
    }

    /// <summary>
    /// True when this preset's sliders matched a Body Type Registry entry at classification time
    /// (<see cref="SliderGroup"/> holds a body type other than the "Unknown" sentinel). Presets
    /// without a detected body type are excluded from distribution by RunPatcher and skipped by
    /// the pre-run unique-label validation.
    /// </summary>
    [JsonIgnore]
    public bool HasDetectedBodyType => !string.IsNullOrWhiteSpace(SliderGroup)
        && !string.Equals(SliderGroup, "Unknown", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public Dictionary<string, BodySlideSlider> SliderValues { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The SliderPresets XML file this preset's slider values were read from at startup (the
    /// last file read, on a duplicate preset name). Lets the Auto-Annotation Sliders pane write edited slider values back.</summary>
    [JsonIgnore]
    public string SourceXmlPath { get; set; } = "";
}

public class AnnotatedDescriptorSignature: BodyShapeDescriptor.LabelSignature
{
    public AnnotatedDescriptorSignature(BodyShapeDescriptor.LabelSignature template)
    {
        Category = template.Category;
        Value = template.Value;
    }
    public AnnotatedDescriptorSignature(BodyShapeDescriptor.LabelSignature template, BodyShapeAnnotationState annotationState)
    {
        Category = template.Category;
        Value = template.Value;
        AnnotationState = annotationState;
        Source = AnnotationStateToSource(annotationState);
    }

    public AnnotatedDescriptorSignature(BodyShapeDescriptor.LabelSignature template, BodyShapeAnnotationSource source)
    {
        Category = template.Category;
        Value = template.Value;
        Source = source;
        AnnotationState = SourceToAnnotationState(source);
    }

    [JsonConstructor]
    public AnnotatedDescriptorSignature([JsonProperty("Category")] string category, [JsonProperty("Value")] string value)
    {
        Category = category;
        Value = value;
        AnnotationState = BodyShapeAnnotationState.Manual;
        Source = BodyShapeAnnotationSource.Manual;
    }

    /// <summary>
    /// Annotation provenance for this entry. Persisted alongside Category/Value so the UI can
    /// surface where each (weight, descriptor) pair came from.
    /// </summary>
    public BodyShapeAnnotationSource Source { get; set; } = BodyShapeAnnotationSource.Manual;

    /// <summary>
    /// Legacy/UI-facing annotation state. Kept in sync with Source via the constructors and helper methods.
    /// </summary>
    [JsonIgnore]
    public BodyShapeAnnotationState AnnotationState { get; set; } = BodyShapeAnnotationState.Manual;

    public BodyShapeDescriptor.LabelSignature ToLabelSignature()
    {
        return new BodyShapeDescriptor.LabelSignature() { Category = Category, Value = Value };
    }

    public override string ToString()
    {
        return this.ToLabelSignature() + " (" + Source.ToString() + ")";
    }

    public static BodyShapeAnnotationSource AnnotationStateToSource(BodyShapeAnnotationState state)
    {
        switch (state)
        {
            case BodyShapeAnnotationState.Manual: return BodyShapeAnnotationSource.Manual;
            case BodyShapeAnnotationState.Library: return BodyShapeAnnotationSource.Library;
            case BodyShapeAnnotationState.RulesBased: return BodyShapeAnnotationSource.RulesBased;
            case BodyShapeAnnotationState.Classifier: return BodyShapeAnnotationSource.Classifier;
            // Mixed/None/legacy mix: fall back to Manual since a single descriptor must have exactly one source.
            default: return BodyShapeAnnotationSource.Manual;
        }
    }

    public static BodyShapeAnnotationState SourceToAnnotationState(BodyShapeAnnotationSource source)
    {
        switch (source)
        {
            case BodyShapeAnnotationSource.Manual: return BodyShapeAnnotationState.Manual;
            case BodyShapeAnnotationSource.Library: return BodyShapeAnnotationState.Library;
            case BodyShapeAnnotationSource.RulesBased: return BodyShapeAnnotationState.RulesBased;
            case BodyShapeAnnotationSource.Classifier: return BodyShapeAnnotationState.Classifier;
            default: return BodyShapeAnnotationState.None;
        }
    }
}

/// <summary>
/// Per-weight-slot preview NPC mapping for the BodySlide preview viewer (Section B).
/// Keys are integer weight slots (0-100); values are male/female NPC FormKeys.
/// int dict keys are safe with Newtonsoft (string-coerced); FormKey dict keys are NOT
/// (Mutagen registers FormKey only as a value-level converter — see RacePreviewNpcsConverter
/// in NifPreviewNpcSettings.cs for why the per-race shape uses a list instead).
/// </summary>
public class OBodyPreviewNpcSettings
{
    public Dictionary<int, PreviewNpcPair> WeightPreviewNpcs { get; set; } = new();
}

[DebuggerDisplay("{SliderName}: {Small} / {Big}")]
/// <summary>One BodySlide slider's authored endpoint values: <see cref="Small"/> at NPC weight 0
/// and <see cref="Big"/> at weight 100, on BodySlide's 0-100 scale.
/// <para><b>These are float, not int, and both facts matter.</b> BodySlide writes fractional values
/// ("26.282051") routinely, so an integer type silently discarded them. Values also legitimately
/// fall outside 0-100 -- preset authors push sliders past the UI limits and SynthEBD applies them
/// literally, matching the deformer. Whether the game clamps them is an open question tracked in
/// <c>SLIDER_FIDELITY_PLAN.md</c>; do not add a clamp here without settling that first.</para></summary>
public class BodySlideSlider
{
    public string SliderName { get; set; }
    public float Big { get; set; }
    public float Small { get; set; }
}


[DebuggerDisplay("{BodyTypeGroup} Rules: {DescriptorClassifiers.Count}")]
public class SliderClassificationRulesByBodyType
{
    public string BodyTypeGroup { get; set; }
    public List<DescriptorClassificationRuleSet> DescriptorClassifiers { get; set; } = new();
}

[DebuggerDisplay("{DescriptorCategory}")]
public class DescriptorClassificationRuleSet
{
    public string DescriptorCategory { get; set; }
    public string DefaultDescriptorValue { get; set; }
    public List<DescriptorAssignmentRuleSet> RuleList { get; set; } = new();
}

[DebuggerDisplay("{SelectedDescriptorValue}")]
public class DescriptorAssignmentRuleSet
{
    public string SelectedDescriptorValue { get; set; }
    public List<AndGatedSliderRuleGroup> RuleListORlogic { get; set; } = new();
}

public class AndGatedSliderRuleGroup
{
    public List<SliderClassificationRule> RuleListANDlogic { get; set; } = new();
}

[DebuggerDisplay("{SliderName} ({SliderType}) {Comparator} {Value}")]
public class SliderClassificationRule
{
    public string SliderName { get; set; }
    public string Comparator { get; set; }
    public int Value { get; set; }
    public BodySliderType SliderType { get; set; }
}

/// <summary>
/// Which slider value a <see cref="SliderClassificationRule"/> tests. BodySlide presets store two
/// authored values per slider — <see cref="BodySlideSlider.Small"/> (weight 0) and
/// <see cref="BodySlideSlider.Big"/> (weight 100) — and the game blends between them linearly by
/// NPC weight. Serialized by name (StringEnumConverter), so new members are additive-safe.
/// </summary>
public enum BodySliderType
{
    /// <summary>Passes if the comparison holds for the Small OR the Big value. Whole-preset semantics: the result is weight-independent.</summary>
    Either,
    /// <summary>Tests the low-weight (weight 0) authored value. Whole-preset semantics.</summary>
    Small,
    /// <summary>Tests the high-weight (weight 100) authored value. Whole-preset semantics.</summary>
    Big,
    /// <summary>
    /// Tests the value the slider actually has at each of the preset's descriptor weight slots
    /// (<c>Small + (Big - Small) * weight/100</c> — the same linear blend the game applies).
    /// A rule containing an Interpolated condition is evaluated once per weight slot, and the
    /// descriptor lands only in the slots where the rule passes, instead of in every slot.
    /// </summary>
    Interpolated
}

/// <summary>
/// Helpers for working with the per-weight descriptor model on <see cref="BodySlideSetting"/>.
/// Centralizes flatten/iteration/mutation logic so call sites don't have to know the slot layout.
/// </summary>
public static class BodySlideSettingExtensions
{
    /// <summary>
    /// Returns every descriptor across every weight slot. Duplicates are not deduplicated --
    /// callers that need uniqueness should project into a HashSet themselves.
    /// </summary>
    public static IEnumerable<AnnotatedDescriptorSignature> EnumerateAllDescriptors(this BodySlideSetting bs)
    {
        if (bs?.BodyShapeDescriptorsByWeight == null) yield break;
        foreach (var slot in bs.BodyShapeDescriptorsByWeight.Values)
        {
            if (slot == null) continue;
            foreach (var d in slot)
            {
                yield return d;
            }
        }
    }

    /// <summary>
    /// Returns the union of descriptors across all weight slots, deduplicated by Category/Value.
    /// </summary>
    public static HashSet<AnnotatedDescriptorSignature> GetDescriptorUnion(this BodySlideSetting bs)
    {
        var result = new HashSet<AnnotatedDescriptorSignature>();
        foreach (var d in bs.EnumerateAllDescriptors())
        {
            result.Add(d);
        }
        return result;
    }

    /// <summary>
    /// Categories the user owns at <paramref name="weight"/>: those recorded in
    /// <see cref="BodySlideSetting.ManualCategoriesByWeight"/> plus those holding a Manual descriptor.
    /// Uses the slot keyed exactly at the weight, else the nearest slot (ties round down), the same
    /// slot <see cref="BodySlideMeasurementEvaluator.CollectExternalDescriptors"/> reads.
    /// </summary>
    public static HashSet<string> GetManualCategories(this BodySlideSetting bs, int weight)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (bs == null) return result;
        foreach (var d in PerWeightDescriptorLookup.GetSlotAtOrNearest(bs, weight) ?? Enumerable.Empty<AnnotatedDescriptorSignature>())
        {
            if (d != null && d.Source == BodyShapeAnnotationSource.Manual && !string.IsNullOrEmpty(d.Category)) result.Add(d.Category);
        }
        if (bs.ManualCategoriesByWeight != null && bs.ManualCategoriesByWeight.Count > 0)
        {
            // Resolve the same slot key the descriptors use, so ownership and values never disagree.
            var slotKeys = bs.BodyShapeDescriptorsByWeight?.Keys ?? (IEnumerable<int>)bs.ManualCategoriesByWeight.Keys;
            int slotWeight = PerWeightDescriptorLookup.ChooseNearestKey(slotKeys, weight);
            if (bs.ManualCategoriesByWeight.TryGetValue(slotWeight, out var categories) && categories != null)
            {
                result.UnionWith(categories.Where(c => !string.IsNullOrEmpty(c)));
            }
        }
        return result;
    }

    /// <summary>
    /// Removes every descriptor whose source isn't Manual. Automatic assignments are computed on
    /// demand and never stored, so any persisted non-Manual entry is a leftover from an earlier
    /// version (library, rule-based or classifier output). Returns the number removed.
    /// </summary>
    public static int StripNonManualDescriptors(this BodySlideSetting bs)
    {
        if (bs?.BodyShapeDescriptorsByWeight == null) return 0;
        int removed = 0;
        foreach (var slot in bs.BodyShapeDescriptorsByWeight.Values)
        {
            if (slot == null) continue;
            removed += slot.RemoveWhere(d => d == null || d.Source != BodyShapeAnnotationSource.Manual);
        }
        return removed;
    }

    /// <summary>
    /// True if any weight slot has at least one descriptor.
    /// </summary>
    public static bool HasAnyDescriptors(this BodySlideSetting bs)
    {
        if (bs?.BodyShapeDescriptorsByWeight == null) return false;
        foreach (var slot in bs.BodyShapeDescriptorsByWeight.Values)
        {
            if (slot != null && slot.Count > 0) return true;
        }
        return false;
    }

    /// <summary>
    /// Adds a descriptor to every existing slot. Used for "applies to whole preset" semantics
    /// (rule-based annotations with TargetWeight == null, manual UI in stage 1).
    /// </summary>
    public static void AddDescriptorToAllSlots(this BodySlideSetting bs, AnnotatedDescriptorSignature descriptor)
    {
        if (bs?.BodyShapeDescriptorsByWeight == null || descriptor == null) return;
        foreach (var slot in bs.BodyShapeDescriptorsByWeight.Values)
        {
            slot.Add(new AnnotatedDescriptorSignature(descriptor.ToLabelSignature(), descriptor.Source));
        }
    }

    /// <summary>
    /// Removes descriptors matching <paramref name="match"/> from every weight slot.
    /// </summary>
    public static int RemoveDescriptorsFromAllSlots(this BodySlideSetting bs, Predicate<AnnotatedDescriptorSignature> match)
    {
        if (bs?.BodyShapeDescriptorsByWeight == null) return 0;
        int removed = 0;
        foreach (var slot in bs.BodyShapeDescriptorsByWeight.Values)
        {
            removed += slot.RemoveWhere(match);
        }
        return removed;
    }

    /// <summary>
    /// Clears every slot but preserves the slot keys themselves.
    /// </summary>
    public static void ClearAllDescriptorSlots(this BodySlideSetting bs)
    {
        if (bs?.BodyShapeDescriptorsByWeight == null) return;
        foreach (var slot in bs.BodyShapeDescriptorsByWeight.Values)
        {
            slot.Clear();
        }
    }

    /// <summary>
    /// Replaces the entire per-weight payload with a single set of descriptors duplicated across every existing slot.
    /// Used by stage 1 single-pane UI dump and by VM_BodySlideExchange when a per-weight payload is unavailable.
    /// </summary>
    public static void SetUniformDescriptors(this BodySlideSetting bs, IEnumerable<AnnotatedDescriptorSignature> descriptors)
    {
        if (bs == null) return;
        bs.ClearAllDescriptorSlots();
        if (descriptors == null) return;
        foreach (var d in descriptors)
        {
            bs.AddDescriptorToAllSlots(d);
        }
    }
}