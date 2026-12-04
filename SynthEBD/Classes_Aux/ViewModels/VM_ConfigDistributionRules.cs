using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Cache;
using Mutagen.Bethesda.Skyrim;
using Noggog;
using System.Collections.ObjectModel;
using ReactiveUI;
using static SynthEBD.VM_NPCAttribute;
using DynamicData;

namespace SynthEBD;

/// <summary>
/// View model for an asset pack's whole-config distribution rules: allowed/disallowed races, race
/// groupings, attributes, BodyGen/BodySlide descriptor filters, probability weighting (and modifiers),
/// added keywords, and weight range. Round-trips to/from <see cref="AssetPack.ConfigDistributionRules"/>.
/// </summary>
public class VM_ConfigDistributionRules : VM, IProbabilityWeighted
{
    private readonly IEnvironmentStateProvider _environmentProvider;
    private readonly VM_SettingsOBody _oBody;
    private readonly Logger _logger;
    private readonly VM_NPCAttributeCreator _attributeCreator;
    private readonly VM_AttributeWeightModifier.Factory _weightModifierFactory;
    private readonly VM_BodyShapeDescriptorSelectionMenu.Factory _descriptorSelectionFactory;
    /// <summary>Autofac factory delegate for constructing the rules under an asset pack.</summary>
    public delegate VM_ConfigDistributionRules Factory(ObservableCollection<VM_RaceGrouping> raceGroupingVMs, VM_AssetPack parentAssetPack);

    /// <summary>Creates the rules VM, building the descriptor-selection menus and race-grouping lists, wiring add commands, and adjusting probability semantics when the pack switches between primary and mix-in.</summary>
    /// <param name="raceGroupingVMs">Race groupings available to the rules.</param>
    /// <param name="parentAssetPack">The owning asset-pack VM.</param>
    /// <param name="environmentProvider">Supplies the link cache for race pickers.</param>
    /// <param name="oBody">OBody settings (BodySlide descriptor source).</param>
    /// <param name="logger">Logger used by the rules summary.</param>
    /// <param name="attributeCreator">Factory for attribute VMs.</param>
    /// <param name="weightModifierFactory">Factory for probability-weight-modifier VMs.</param>
    /// <param name="descriptorSelectionFactory">Factory for descriptor-selection menus.</param>
    public VM_ConfigDistributionRules(ObservableCollection<VM_RaceGrouping> raceGroupingVMs, VM_AssetPack parentAssetPack, IEnvironmentStateProvider environmentProvider, VM_SettingsOBody oBody, Logger logger, VM_NPCAttributeCreator attributeCreator, VM_AttributeWeightModifier.Factory weightModifierFactory, VM_BodyShapeDescriptorSelectionMenu.Factory descriptorSelectionFactory)
    {
        _environmentProvider = environmentProvider;
        _oBody = oBody;
        _logger = logger;
        _attributeCreator = attributeCreator;
        _weightModifierFactory = weightModifierFactory;
        _descriptorSelectionFactory = descriptorSelectionFactory;

        SubscribedRaceGroupings = raceGroupingVMs;
        ParentAssetPack = parentAssetPack;

        AllowedRaceGroupings = new VM_RaceGroupingCheckboxList(SubscribedRaceGroupings);
        DisallowedRaceGroupings = new VM_RaceGroupingCheckboxList(SubscribedRaceGroupings);
        if (parentAssetPack.TrackedBodyGenConfig != null)
        {
            AllowedBodyGenDescriptors = _descriptorSelectionFactory(parentAssetPack.TrackedBodyGenConfig.DescriptorUI, SubscribedRaceGroupings, parentAssetPack, true, DescriptorMatchMode.All, false);
            DisallowedBodyGenDescriptors = _descriptorSelectionFactory(parentAssetPack.TrackedBodyGenConfig.DescriptorUI, SubscribedRaceGroupings, parentAssetPack, true, DescriptorMatchMode.Any, false);
        }
        AllowedBodySlideDescriptors = _descriptorSelectionFactory(oBody.DescriptorUI, SubscribedRaceGroupings, parentAssetPack, true, DescriptorMatchMode.All, false);
        DisallowedBodySlideDescriptors = _descriptorSelectionFactory(oBody.DescriptorUI, SubscribedRaceGroupings, parentAssetPack, true, DescriptorMatchMode.Any, false);
        PrioritizedBodySlideDescriptors = _descriptorSelectionFactory(oBody.DescriptorUI, SubscribedRaceGroupings, parentAssetPack, false, DescriptorMatchMode.All, true);

        //UI-related

        AddAllowedAttribute = new RelayCommand(
            canExecute: _ => true,
            execute: _ => AllowedAttributes.Add(_attributeCreator.CreateNewFromUI(AllowedAttributes, true, null, parentAssetPack.AttributeGroupMenu.Groups))
        );

        AddDisallowedAttribute = new RelayCommand(
            canExecute: _ => true,
            execute: _ => DisallowedAttributes.Add(_attributeCreator.CreateNewFromUI(DisallowedAttributes, false, null, parentAssetPack.AttributeGroupMenu.Groups))
        );

        AddProbabilityWeightModifier = new RelayCommand(
            canExecute: _ => true,
            execute: _ => ProbabilityWeightModifiers.Add(_weightModifierFactory(ProbabilityWeightModifiers, parentAssetPack.AttributeGroupMenu.Groups))
        );

        AddNPCKeyword = new RelayCommand(
            canExecute: _ => true,
            execute: _ => AddKeywords.Add(new VM_CollectionMemberString("", this.AddKeywords))
        );
        
        _environmentProvider.WhenAnyValue(x => x.LinkCache)
            .Subscribe(x => LinkCache = x)
            .DisposeWith(this);

        ParentAssetPack.WhenAnyValue(x => x.ConfigType).Subscribe(x =>
        {
            if (x == AssetPackType.Primary)
            {
                ProbabilityLabelStr = "Distribution Probability Weighting";
                bIsMixIn = false;
                if (ProbabilityWeighting / 100 >= 1)
                {
                    ProbabilityWeighting /= 100;
                }
            }
            else if (x == AssetPackType.MixIn)
            {
                ProbabilityLabelStr = "Distribution Probability";
                if (ProbabilityWeighting * 100 <= 100)
                {
                    ProbabilityWeighting *= 100;
                }
                bIsMixIn = true;
            }
        }).DisposeWith(this);
    }

    public ObservableCollection<FormKey> AllowedRaces { get; set; } = new();
    public VM_RaceGroupingCheckboxList AllowedRaceGroupings { get; set; }
    public ObservableCollection<FormKey> DisallowedRaces { get; set; } = new();
    public VM_RaceGroupingCheckboxList DisallowedRaceGroupings { get; set; }
    public ObservableCollection<VM_NPCAttribute> AllowedAttributes { get; set; } = new();
    public ObservableCollection<VM_NPCAttribute> DisallowedAttributes { get; set; } = new();
    public ObservableCollection<VM_AttributeWeightModifier> ProbabilityWeightModifiers { get; set; } = new();
    public bool DistributionEnabled { get; set; } = true;
    public bool AllowUnique { get; set; } = true;
    public bool AllowNonUnique { get; set; } = true;
    public ObservableCollection<VM_CollectionMemberString> AddKeywords { get; set; } = new();
    public double ProbabilityWeighting { get; set; } = 1;
    public VM_BodyShapeDescriptorSelectionMenu AllowedBodyGenDescriptors { get; set; }
    public VM_BodyShapeDescriptorSelectionMenu DisallowedBodyGenDescriptors { get; set; }
    public VM_BodyShapeDescriptorSelectionMenu AllowedBodySlideDescriptors { get; set; }
    public VM_BodyShapeDescriptorSelectionMenu DisallowedBodySlideDescriptors { get; set; }
    public VM_BodyShapeDescriptorSelectionMenu PrioritizedBodySlideDescriptors { get; set; }

    /// <summary>Disposes these rules' subscriptions plus the descriptor menus they own.</summary>
    public override void Dispose()
    {
        AllowedBodyGenDescriptors?.Dispose();
        DisallowedBodyGenDescriptors?.Dispose();
        AllowedBodySlideDescriptors?.Dispose();
        DisallowedBodySlideDescriptors?.Dispose();
        PrioritizedBodySlideDescriptors?.Dispose();
        base.Dispose();
    }
    public NPCWeightRange WeightRange { get; set; } = new();

    //UI-related
    public ILinkCache LinkCache { get; private set; }
    public IEnumerable<Type> RacePickerFormKeys { get; set; } = typeof(IRaceGetter).AsEnumerable();

    public RelayCommand AddAllowedAttribute { get; }
    public RelayCommand AddDisallowedAttribute { get; }
    public RelayCommand AddProbabilityWeightModifier { get; }
    public RelayCommand AddNPCKeyword { get; }
    public VM_AssetPack ParentAssetPack { get; set; }
    public ObservableCollection<VM_RaceGrouping> SubscribedRaceGroupings { get; set; }
    public string ProbabilityLabelStr { get; set; } = "Distribution Probability Weighting";
    public bool bIsMixIn { get; set; } = false;

    /// <summary>Populates this VM from a persisted distribution-rules model.</summary>
    /// <param name="model">The rules model to load; ignored when null.</param>
    /// <param name="raceGroupingVMs">Race groupings used to resolve grouping selections.</param>
    /// <param name="parentAssetPack">The owning asset-pack VM (attribute-group source).</param>
    public void CopyInViewModelFromModel(AssetPack.ConfigDistributionRules model, ObservableCollection<VM_RaceGrouping> raceGroupingVMs, VM_AssetPack parentAssetPack)
    {
        if (model != null)
        {
            Noggog.ListExt.AddRange(AllowedRaces, model.AllowedRaces);
            AllowedRaceGroupings.CopyInRaceGroupingsByLabel(model.AllowedRaceGroupings, raceGroupingVMs);
            Noggog.ListExt.AddRange(DisallowedRaces, model.DisallowedRaces);
            DisallowedRaceGroupings.CopyInRaceGroupingsByLabel(model.DisallowedRaceGroupings, raceGroupingVMs);
            _attributeCreator.CopyInFromModels(model.AllowedAttributes, AllowedAttributes, parentAssetPack.AttributeGroupMenu.Groups, true, null);
            _attributeCreator.CopyInFromModels(model.DisallowedAttributes, DisallowedAttributes, parentAssetPack.AttributeGroupMenu.Groups, false, null);
            ProbabilityWeightModifiers.Clear();
            foreach (var m in model.ProbabilityWeightModifiers)
            {
                ProbabilityWeightModifiers.Add(VM_AttributeWeightModifier.GetViewModelFromModel(m, ProbabilityWeightModifiers, parentAssetPack.AttributeGroupMenu.Groups, _weightModifierFactory, _attributeCreator));
            }
            DistributionEnabled = model.DistributionEnabled;
            AllowUnique = model.AllowUnique;
            AllowNonUnique = model.AllowNonUnique;
            VM_CollectionMemberString.CopyInObservableCollectionFromICollection(model.AddKeywords, AddKeywords);
            ProbabilityWeighting = model.ProbabilityWeighting;
            WeightRange = model.WeightRange;

            if (parentAssetPack.TrackedBodyGenConfig != null)
            {
                AllowedBodyGenDescriptors.CopyInFromHashSet(model.AllowedBodyGenDescriptors);
                DisallowedBodyGenDescriptors.CopyInFromHashSet(model.DisallowedBodyGenDescriptors);
            }

            AllowedBodySlideDescriptors.CopyInFromHashSet(model.AllowedBodySlideDescriptors);
            DisallowedBodySlideDescriptors.CopyInFromHashSet(model.DisallowedBodySlideDescriptors);
            PrioritizedBodySlideDescriptors.CopyInFromHashSet(model.PrioritizedBodySlideDescriptors);
        }
    }

    /// <summary>Projects this VM back into an <see cref="AssetPack.ConfigDistributionRules"/> model.</summary>
    /// <returns>The populated model.</returns>
    public AssetPack.ConfigDistributionRules DumpViewModelToModel()
    {
        var model = new AssetPack.ConfigDistributionRules();

        model.AllowedRaces = AllowedRaces.ToHashSet();
        model.AllowedRaceGroupings = AllowedRaceGroupings.RaceGroupingSelections.Where(x => x.IsSelected).Select(x => x.SubscribedMasterRaceGrouping.Label).ToHashSet();
        model.DisallowedRaces = DisallowedRaces.ToHashSet();
        model.DisallowedRaceGroupings = DisallowedRaceGroupings.RaceGroupingSelections.Where(x => x.IsSelected).Select(x => x.SubscribedMasterRaceGrouping.Label).ToHashSet();
        model.AllowedAttributes = VM_NPCAttribute.DumpViewModelsToModels(AllowedAttributes);
        model.DisallowedAttributes = VM_NPCAttribute.DumpViewModelsToModels(DisallowedAttributes);
        model.ProbabilityWeightModifiers = ProbabilityWeightModifiers.Select(x => x.DumpViewModelToModel()).ToList();
        model.DistributionEnabled = DistributionEnabled;
        model.AllowUnique = AllowUnique;
        model.AllowNonUnique = AllowNonUnique;
        model.AddKeywords = AddKeywords.Select(x => x.Content).ToHashSet();
        model.ProbabilityWeighting = ProbabilityWeighting;
        model.WeightRange = WeightRange;

        model.AllowedBodyGenDescriptors = AllowedBodyGenDescriptors?.DumpToHashSet() ?? new();
        model.AllowedBodyGenMatchMode = AllowedBodyGenDescriptors?.MatchMode ?? DescriptorMatchMode.All;
        model.DisallowedBodyGenDescriptors = DisallowedBodyGenDescriptors?.DumpToHashSet() ?? new();
        model.DisallowedBodyGenMatchMode = DisallowedBodyGenDescriptors?.MatchMode ?? DescriptorMatchMode.Any;
        model.AllowedBodySlideDescriptors = AllowedBodySlideDescriptors.DumpToHashSet();
        model.AllowedBodySlideMatchMode = AllowedBodySlideDescriptors.MatchMode;
        model.DisallowedBodySlideDescriptors = DisallowedBodySlideDescriptors.DumpToHashSet();
        model.DisallowedBodySlideMatchMode = DisallowedBodySlideDescriptors.MatchMode;

        model.PrioritizedBodySlideDescriptors = PrioritizedBodySlideDescriptors.DumpToPrioritizedHashSet();

        return model;
    }

    /// <summary>Returns a human-readable summary of the active config-wide rules (for verbose logging), or an empty list when no rules are set.</summary>
    /// <returns>The summary lines (with a header) or an empty list.</returns>
    public List<string> GetRulesSummary()
    {
        List<string> rulesSummary = new();
        string tmpReport = "";
        if (_logger.GetRaceLogString("Allowed", AllowedRaces, out tmpReport)) { rulesSummary.Add(tmpReport); }
        if (_logger.GetRaceGroupingLogString("Allowed", AllowedRaceGroupings, out tmpReport)) { rulesSummary.Add(tmpReport); }
        if (_logger.GetRaceLogString("Disallowed", DisallowedRaces, out tmpReport)) { rulesSummary.Add(tmpReport); }
        if (_logger.GetRaceGroupingLogString("Disallowed", DisallowedRaceGroupings, out tmpReport)) { rulesSummary.Add(tmpReport); }
        if (_logger.GetAttributeLogString("Allowed", AllowedAttributes, out tmpReport)) { rulesSummary.Add(tmpReport); }
        if (_logger.GetAttributeLogString("Disallowed", DisallowedAttributes, out tmpReport)) { rulesSummary.Add(tmpReport); }
        if (!AllowUnique) { rulesSummary.Add("Unique NPCs: Disallowed"); }
        if (!AllowNonUnique) { rulesSummary.Add("Generic NPCs: Disallowed"); }
        if (ProbabilityWeighting != 1) { rulesSummary.Add("Probability Weighting: " + ProbabilityWeighting.ToString()); }
        if (WeightRange.Lower != 0 || WeightRange.Upper != 100) { rulesSummary.Add("Weight Range: " + WeightRange.Lower.ToString() + " to " + WeightRange.Upper.ToString()); }

        if (rulesSummary.Any())
        {
            rulesSummary.Insert(0, "");
            rulesSummary.Insert(0, "Whole-Config Distribution Rules:");
        }
        
        return rulesSummary;
    }
}