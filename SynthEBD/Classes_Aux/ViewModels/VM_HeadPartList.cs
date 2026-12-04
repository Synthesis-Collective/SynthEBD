using DynamicData.Binding;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Cache;
using Mutagen.Bethesda.Skyrim;
using ReactiveUI;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using static SynthEBD.VM_NPCAttribute;
using Noggog;
using DynamicData;

namespace SynthEBD
{
    /// <summary>
    /// View model for one head-part type's list (e.g. Hair, Eyes): the head parts, gender filtering, the
    /// type-level rules, and a 3D FaceGen preview that re-renders the selected part on a resolved preview NPC.
    /// </summary>
    public class VM_HeadPartList : VM
    {
        private readonly IEnvironmentStateProvider _environmentProvider;
        private readonly Logger _logger;
        private readonly VM_Settings_Headparts _headPartMenuVM;
        private readonly VM_NPCAttributeCreator _attributeCreator;
        private readonly VM_SettingsOBody _oBodySettings;
        private readonly VM_HeadPartPlaceHolder.Factory _placeHolderFactory;
        private readonly VM_HeadPart.Factory _headPartFactory;
        private readonly VM_HeadPartCategoryRules.Factory _headPartCategoryRulesFactory;
        private readonly VM_BodyShapeDescriptorSelectionMenu.Factory _descriptorSelectionFactory;
        private readonly FaceGenPreviewService _faceGenPreviewService;
        private readonly VM_NifPreviewNpcSettings _nifPreviewNpcSettings;
        private readonly PatcherState _patcherState;

        private CancellationTokenSource? _previewCts;

        /// <summary>Autofac factory delegate for constructing a head-part list for one type.</summary>
        public delegate VM_HeadPartList Factory(ObservableCollection<VM_RaceGrouping> raceGroupingVMs, HeadPart.TypeEnum type);
        /// <summary>Creates the list, building the type rules and alphabetizer and wiring selection/gender/preview subscriptions and the delete-all command.</summary>
        public VM_HeadPartList(ObservableCollection<VM_RaceGrouping> raceGroupingVMs,
            HeadPart.TypeEnum type,
            VM_Settings_Headparts headPartMenuVM,
            VM_SettingsOBody oBodyMenuVM,
            VM_NPCAttributeCreator attributeCreator,
            IEnvironmentStateProvider environmentProvider,
            Logger logger,
            VM_HeadPartPlaceHolder.Factory placeHolderFactory,
            VM_HeadPart.Factory headPartFactory,
            VM_HeadPartCategoryRules.Factory headPartCategoryRulesFactory,
            VM_BodyShapeDescriptorSelectionMenu.Factory descriptorSelectionFactory,
            VM_CharacterViewer characterViewer,
            FaceGenPreviewService faceGenPreviewService,
            VM_NifPreviewNpcSettings nifPreviewNpcSettings,
            PatcherState patcherState)
        {
            _environmentProvider = environmentProvider;
            _logger = logger;
            _headPartMenuVM = headPartMenuVM;
            _attributeCreator = attributeCreator;
            _oBodySettings = oBodyMenuVM;
            _placeHolderFactory = placeHolderFactory;
            _headPartFactory = headPartFactory;
            _headPartCategoryRulesFactory = headPartCategoryRulesFactory;
            _descriptorSelectionFactory = descriptorSelectionFactory;
            _faceGenPreviewService = faceGenPreviewService;
            _nifPreviewNpcSettings = nifPreviewNpcSettings;
            _patcherState = patcherState;

            Type = type;
            CharacterViewer = characterViewer;

            TypeRuleSet = _headPartCategoryRulesFactory(raceGroupingVMs);

            Alphabetizer = new(HeadPartList, x => x.Label, new(System.Windows.Media.Colors.MediumPurple));

            this.WhenAnyValue(vm => vm.SelectedPlaceHolder)
             .Buffer(2, 1)
             .Select(b => (Previous: b[0], Current: b[1]))
             .Subscribe(t => {
                 if (t.Previous != null && t.Previous.AssociatedViewModel != null)
                 {
                     t.Previous.AssociatedModel = t.Previous.AssociatedViewModel.DumpToModel();
                     // The editor's descriptor menus and BodyGen-config subscriptions would
                     // otherwise keep every head part the user has clicked alive.
                     t.Previous.AssociatedViewModel.Dispose();
                     t.Previous.AssociatedViewModel = null;
                 }

                 if (t.Current != null)
                 {
                     DisplayedHeadPart = _headPartFactory(t.Current.AssociatedModel.HeadPartFormKey, t.Current, _oBodySettings.DescriptorUI, raceGroupingVMs, _headPartMenuVM);
                     DisplayedHeadPart.CopyInFromModel(t.Current.AssociatedModel);
                 }
             }).DisposeWith(this);

            this.WhenAnyValue(x => x.GenderToggle).Subscribe(x => UpdateList()).DisposeWith(this);
            HeadPartList.ToObservableChangeSet().Throttle(TimeSpan.FromMilliseconds(100), RxApp.MainThreadScheduler).Subscribe(_ => UpdateList()).DisposeWith(this);

            _environmentProvider.WhenAnyValue(x => x.LinkCache)
                .Subscribe(x => lk = x)
                .DisposeWith(this);

            // Preview: react to selection changes, "See Original" toggle, NPC override,
            // and the lock toggle. Throttled so rapid changes only trigger the final state.
            Observable.Merge(
                    this.WhenAnyValue(x => x.SelectedPlaceHolder).Select(_ => Unit.Default),
                    this.WhenAnyValue(x => x.ShowOriginal).Select(_ => Unit.Default),
                    this.WhenAnyValue(x => x.PreviewNpcOverride).Select(_ => Unit.Default),
                    this.WhenAnyValue(x => x.LockPreviewNpc).Select(_ => Unit.Default))
                .Throttle(TimeSpan.FromMilliseconds(250), RxApp.TaskpoolScheduler)
                .ObserveOn(RxApp.MainThreadScheduler)
                .Subscribe(_ => { var t = RefreshPreviewAsync(); })
                .DisposeWith(this);

            DeleteAll = new RelayCommand(
                canExecute: _ => true,
                execute: _ => {
                    if (MessageWindow.DisplayNotificationYesNo("Batch Deletion", "Are you sure you want to delete all headparts in this list?"))
                    {
                        foreach (var hp in DisplayedList.ToArray())
                        {
                            if (HeadPartList.Contains(hp))
                            {
                                HeadPartList.Remove(hp);
                            }
                        }
                        DisplayedHeadPart = null;
                    }
                }
            );
        }

        public ObservableCollection<VM_HeadPartPlaceHolder> HeadPartList { get; set; } = new();
        public ObservableCollection<VM_HeadPartPlaceHolder> DisplayedList { get; set; } = new();
        public VM_HeadPartPlaceHolder SelectedPlaceHolder { get; set; }
        public VM_HeadPart DisplayedHeadPart { get; set; }
        public VM_HeadPartCategoryRules TypeRuleSet { get; set; }
        public DisplayGender GenderToggle { get; set; } = DisplayGender.Both;
        public VM_Alphabetizer<VM_HeadPartPlaceHolder, string> Alphabetizer { get; set; }
        public RelayCommand DeleteAll { get; }
        public HeadPart.TypeEnum Type { get; }
        public VM_CharacterViewer CharacterViewer { get; }
        public bool ShowOriginal { get; set; } = false;
        public FormKey PreviewNpcOverride { get; set; } = FormKey.Null;
        public bool LockPreviewNpc { get; set; } = false;
        public ILinkCache lk { get; private set; }
        public IEnumerable<Type> NPCPickerFormKeys { get; } = typeof(INpcGetter).AsEnumerable();
        private FormKey _lastLoadedNpc = FormKey.Null;

        /// <summary>Rebuilds <see cref="DisplayedList"/> from <see cref="HeadPartList"/>, filtered by the current gender toggle.</summary>
        public void UpdateList()
        {
            DisplayedList.Clear();
            foreach (var headPart in HeadPartList)
            {
                if (GenderToggle == DisplayGender.Both || (GenderToggle == DisplayGender.Male && headPart.AssociatedModel.bAllowMale) || (GenderToggle == DisplayGender.Female && headPart.AssociatedModel.bAllowFemale))
                {
                    DisplayedList.Add(headPart);
                }
            }
        }

        /// <summary>Populates the head-part list and type rules from a settings model.</summary>
        /// <param name="model">The head-part-type settings to load.</param>
        /// <param name="raceGroupingVMs">Race groupings (passed through to rules).</param>
        /// <param name="attributeGroupMenu">Attribute-group menu (passed through to rules).</param>
        public void CopyInFromModel(Settings_HeadPartType model, ObservableCollection<VM_RaceGrouping> raceGroupingVMs, VM_AttributeGroupMenu attributeGroupMenu)
        {
            foreach (var hp in model.HeadParts)
            {
                HeadPartList.Add(_placeHolderFactory(hp, HeadPartList));
            }

            TypeRuleSet.CopyInFromModel(model);
        }

        /// <summary>Writes the head-part list and type rules back into a settings model.</summary>
        /// <param name="model">The head-part-type settings to update.</param>
        public void DumpToModel(Settings_HeadPartType model)
        {
            TypeRuleSet.DumpToModel(model);

            if (DisplayedHeadPart != null)
            {
                DisplayedHeadPart.AssociatedModel = DisplayedHeadPart.DumpToModel();
            }

            model.HeadParts = HeadPartList.Select(x => x.AssociatedModel).ToList();
        }

        /// <summary>Renders a preview of the selected head part on a resolved preview NPC — baking a temp FaceGen NIF with the part applied unless "See Original" is set — cancelling any in-flight preview first.</summary>
        private async Task RefreshPreviewAsync()
        {
            _previewCts?.Cancel();
            var cts = new CancellationTokenSource();
            _previewCts = cts;
            var ct = cts.Token;

            var selected = SelectedPlaceHolder;
            var displayed = DisplayedHeadPart;
            if (selected == null || displayed == null)
            {
                CharacterViewer.ClearScene();
                return;
            }

            var linkCache = _environmentProvider.LinkCache;
            if (linkCache == null) return;

            Gender gender = ResolveGenderForHeadPart(displayed);
            FormKey previewNpc;
            if (!PreviewNpcOverride.IsNull)
            {
                previewNpc = PreviewNpcOverride;
                _lastLoadedNpc = previewNpc;
            }
            else if (LockPreviewNpc && !_lastLoadedNpc.IsNull)
            {
                previewNpc = _lastLoadedNpc;
            }
            else
            {
                previewNpc = ResolvePreviewNpc(displayed, gender);
                _lastLoadedNpc = previewNpc;
            }

            if (previewNpc.IsNull)
            {
                _logger.LogMessage("HeadPart preview: no preview NPC available for " + displayed.FormKey + " (gender=" + gender + ")");
                return;
            }

            try
            {
                if (ShowOriginal)
                {
                    await CharacterViewer.LoadNpcAsync(previewNpc, lk);
                }
                else
                {
                    var headPartFormKey = selected.AssociatedModel.HeadPartFormKey;
                    if (headPartFormKey.IsNull)
                    {
                        await CharacterViewer.LoadNpcAsync(previewNpc, lk);
                        return;
                    }

                    string? nifPath = await _faceGenPreviewService.GeneratePreviewFaceGenAsync(
                        previewNpc, Type, headPartFormKey, ct);

                    if (ct.IsCancellationRequested) return;

                    await CharacterViewer.LoadNpcAsync(previewNpc, lk, overrideHeadMeshAbsolutePath: nifPath);
                }
            }
            catch (OperationCanceledException)
            {
                // expected when a newer selection superseded this one
            }
            catch (Exception ex)
            {
                _logger.LogError("HeadPart preview failed: " + ex.Message);
            }
        }

        /// <summary>Chooses a preview gender from the head part's allowed sexes, falling back to the gender toggle.</summary>
        /// <param name="hp">The head part being previewed.</param>
        /// <returns>The gender to preview as.</returns>
        private Gender ResolveGenderForHeadPart(VM_HeadPart hp)
        {
            if (hp.bAllowFemale && !hp.bAllowMale) return Gender.Female;
            if (hp.bAllowMale && !hp.bAllowFemale) return Gender.Male;
            if (GenderToggle == DisplayGender.Male) return Gender.Male;
            return Gender.Female;
        }

        /// <summary>Resolves a preview NPC for a head part by trying its effective allowed races, falling back to the default preview NPC for the gender.</summary>
        /// <param name="hp">The head part being previewed.</param>
        /// <param name="gender">The preview gender.</param>
        /// <returns>A preview NPC FormKey, or the gender default.</returns>
        private FormKey ResolvePreviewNpc(VM_HeadPart hp, Gender gender)
        {
            var effectiveRaces = hp.GetEffectiveAllowedRaces(_patcherState.GeneralSettings.RaceGroupings);
            foreach (var race in effectiveRaces)
            {
                var candidate = _nifPreviewNpcSettings.ResolveNpc(race, gender);
                if (!candidate.IsNull) return candidate;
            }

            return gender == Gender.Female
                ? _nifPreviewNpcSettings.DefaultRow.FemaleNpc
                : _nifPreviewNpcSettings.DefaultRow.MaleNpc;
        }
    }

    /// <summary>Gender filter for a head-part list display.</summary>
    public enum DisplayGender
    {
        /// <summary>Show parts allowed for either sex.</summary>
        Both,
        /// <summary>Show only male-allowed parts.</summary>
        Male,
        /// <summary>Show only female-allowed parts.</summary>
        Female
    }
}
