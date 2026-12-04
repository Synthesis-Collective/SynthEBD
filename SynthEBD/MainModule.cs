using Autofac;
using static SynthEBD.VM_BodyShapeDescriptor;
using static SynthEBD.VM_ConfigPathRemapper;
using static SynthEBD.VM_NPCAttribute;

namespace SynthEBD;

/// <summary>
/// Autofac module that wires up the SynthEBD object graph: backend singletons (logging, IO
/// handlers, <see cref="PatcherState"/>, <see cref="SaveLoader"/>, <see cref="Patcher"/>,
/// path/update/validation helpers), the singleton main-UI view models plus transient
/// per-item view models, CharacterViewer host adapters bound behind the viewer's neutral
/// interfaces, and the patcher-stage components. Mode-specific providers (settings/environment
/// source, environment state) are registered by the individual <see cref="App"/> startup paths
/// rather than here.
/// </summary>
public class MainModule : Autofac.Module
{
    /// <summary>
    /// Registers all SynthEBD types with the container. Most backend and main-UI types are
    /// <c>SingleInstance</c>; per-item/DTO view models are transient. Also configures the
    /// <see cref="SynthEbdViewerHostStateRegistry"/> via a build callback that stores lazy
    /// resolver lambdas (so the not-yet-constructible environment provider is resolved on
    /// first viewer use rather than at container-build time).
    /// </summary>
    protected override void Load(ContainerBuilder builder)
    {
        // Singletons

        //logging
        builder.RegisterType<Logger>().AsSelf().SingleInstance();

        //IO
        builder.RegisterType<PatcherIO>().AsSelf().SingleInstance();
        builder.RegisterType<IO_Aux>().AsSelf().SingleInstance();
        builder.RegisterType<SettingsIO_General>().AsSelf().SingleInstance().AsImplementedInterfaces();
        builder.RegisterType<SettingsIO_AssetPack>().AsSelf().SingleInstance();
        builder.RegisterType<SettingsIO_BodyGen>().AsSelf().SingleInstance();
        builder.RegisterType<SettingsIO_OBody>().AsSelf().SingleInstance().AsImplementedInterfaces();
        builder.RegisterType<SettingsIO_BodyTypeRules>().AsSelf().SingleInstance();
        builder.RegisterType<SettingsIO_SpecificNPCAssignments>().AsSelf().SingleInstance();
        builder.RegisterType<SettingsIO_BlockList>().AsSelf().SingleInstance();
        builder.RegisterType<SettingsIO_HeadParts>().AsSelf().SingleInstance().AsImplementedInterfaces();
        builder.RegisterType<SettingsIO_Height>().AsSelf().SingleInstance();
        builder.RegisterType<SettingsIO_ModManager>().AsSelf().SingleInstance();
        builder.RegisterType<SettingsIO_Misc>().AsSelf().SingleInstance();
        builder.RegisterType<FaceTextureScriptWriter>().AsSelf().SingleInstance();
        builder.RegisterType<HeadPartWriter>().AsSelf().SingleInstance();
        builder.RegisterType<OBodyWriter>().AsSelf().SingleInstance();
        builder.RegisterType<BodyGenWriter>().AsSelf().SingleInstance();
        builder.RegisterType<FirstLaunch>().AsSelf().SingleInstance();
        builder.RegisterType<SkyPatcherInterface>().AsSelf().SingleInstance();

        // UI components (main)
        builder.RegisterType<MainWindow_ViewModel>().AsSelf().SingleInstance();
        builder.RegisterType<DisplayedItemVm>().AsSelf().SingleInstance();
        builder.RegisterType<VM_StatusBar>().AsSelf().SingleInstance();
        builder.RegisterType<VM_NavPanel>().AsSelf().SingleInstance();
        builder.RegisterType<VM_RunButton>().AsSelf().SingleInstance();
        builder.RegisterType<VM_Settings_General>().AsSelf().SingleInstance();
        builder.RegisterType<VM_NifPreviewNpcSettings>().AsSelf().SingleInstance();
        builder.RegisterType<PreviewNpcResolver>().AsSelf().SingleInstance();
        builder.RegisterType<SubgroupTextureMapper>().AsSelf().SingleInstance();
        builder.RegisterType<FaceGenPreviewService>().AsSelf().SingleInstance();
        builder.RegisterType<VM_Dashboard>().AsSelf().SingleInstance();
        builder.RegisterType<VM_SettingsTexMesh>().AsSelf().SingleInstance();
        builder.RegisterType<VM_ConfigEditor>().AsSelf().SingleInstance();
        builder.RegisterType<VM_SettingsDestandalone>().AsSelf().SingleInstance();
        builder.RegisterType<VM_SettingsBodyGen>().AsSelf().SingleInstance();
        builder.RegisterType<VM_SettingsOBody>().AsSelf().SingleInstance();
        builder.RegisterType<VM_SettingsHeight>().AsSelf().SingleInstance();
        builder.RegisterType<VM_Settings_Headparts>().AsSelf().SingleInstance();
        builder.RegisterType<VM_SettingsModManager>().AsSelf().SingleInstance();
        builder.RegisterType<VM_BlockListUI>().AsSelf().SingleInstance();
        builder.RegisterType<VM_ConsistencyUI>().AsSelf().SingleInstance();
        builder.RegisterType<VM_SpecificNPCAssignmentsUI>().AsSelf().SingleInstance();        
        builder.RegisterType<VM_LogDisplay>().AsSelf().SingleInstance();
        builder.RegisterType<VM_AssetDistributionSimulator>().AsSelf().SingleInstance();

        // UI components (sub-menus)
        builder.RegisterType<VM_DetailedReportNPCSelector>().AsSelf().SingleInstance();
        builder.RegisterType<VM_BodyGenMiscMenu>().AsSelf().SingleInstance();
        builder.RegisterType<VM_OBodyMiscSettings>().AsSelf().SingleInstance();
        builder.RegisterType<VM_BodyTypeRegistry>().AsSelf().SingleInstance();
        builder.RegisterType<VM_BodyTypeProfileEditor>().AsSelf().SingleInstance();
        builder.RegisterType<VM_OBodyPreviewNpcSettings>().AsSelf().SingleInstance();
        builder.RegisterType<VM_BodySlidesMenu>().AsSelf().SingleInstance();
        builder.RegisterType<VM_HeadPartImport>().AsSelf().SingleInstance();
        builder.RegisterType<ConfigDrafter>().AsSelf().SingleInstance();
        builder.RegisterType<VM_ConfigDrafter>().AsSelf().SingleInstance();
        builder.RegisterType<VM_AssetReplicateTextureRemover>().AsSelf().SingleInstance();
        // DEPRECATED / LEGACY: the "Annotator Training" feature (ML-on-slider-values, never fully
        // implemented; superseded by the geometry/measurement-based Body Type Registry + Profiles).
        // Its UI entry point is hidden; these registrations are kept only so the retained code still
        // resolves if the avenue is revisited. See VM_OBodyTrainer.
        builder.RegisterType<VM_OBodyTrainer>().AsSelf().SingleInstance();
        builder.RegisterType<VM_OBodyTrainerExporter>().AsSelf().SingleInstance();
        builder.RegisterType<VM_TexMeshBatchActions>().AsSelf().SingleInstance();

        // UI Infrastructure
        builder.RegisterType<VM_NPCAttributeCreator>().AsSelf().SingleInstance();
        builder.RegisterType<VM_BodyShapeDescriptorCreator>().AsSelf().SingleInstance();

        // Back End Infrastructure
        builder.RegisterType<PatcherSettingsSourceProvider>().AsSelf().SingleInstance();
        builder.RegisterType<PatcherState>().AsSelf().SingleInstance();
        builder.RegisterType<Patcher>().AsSelf().SingleInstance();
        builder.RegisterType<SaveLoader>().AsSelf().SingleInstance();
        builder.RegisterType<ViewModelLoader>().AsSelf().SingleInstance();
        builder.RegisterType<PatchableRaceResolver>().AsSelf().SingleInstance();
        builder.RegisterType<PreRunValidation>().AsSelf().SingleInstance();
        builder.RegisterType<SynthEBDPaths>().AsSelf().SingleInstance();
        builder.RegisterType<UpdateHandler>().AsSelf().SingleInstance();
        builder.RegisterType<BSAHandler>().AsSelf().SingleInstance();

        // CharacterViewer host adapters — bind SynthEBD's concrete types behind the
        // modular CharacterViewer interfaces. The viewer subsystem only sees the
        // interfaces, so it can be reused by other host apps that supply their own
        // adapters. See CharacterViewerHost/ for the abstractions and adapters.
        builder.RegisterType<SynthEbdViewerLoggerAdapter>().As<IRenderLogger>().SingleInstance();
        builder.RegisterType<SynthEbdSettingsAdapter>().As<ICharacterViewerSettings>().SingleInstance();
        builder.RegisterType<SynthEbdDataFolderAdapter>().As<IDataFolderProvider>().SingleInstance();
        builder.RegisterType<SynthEbdBsaProviderAdapter>().As<IBsaArchiveProvider>().SingleInstance();
        builder.RegisterType<SynthEbdNpcMeshDataSourceAdapter>().As<INpcMeshDataSource>().SingleInstance();
        // Routes VM_CharacterViewer's pending-scene field writes to the WPF
        // dispatcher (UC_CharacterViewer's render callback runs on the UI
        // thread). The offscreen renderer constructs the VM with the default
        // InlineRenderThreadMarshaller instead — see Phase D.
        builder.RegisterType<WpfDispatcherMarshaller>().As<IRenderThreadMarshaller>().SingleInstance();

        builder.RegisterType<GameAssetResolver>().AsSelf().SingleInstance();
        builder.RegisterType<InstalledBodyTypeDetector>().AsSelf().SingleInstance();
        builder.RegisterType<BodyTypeSourceMeshes>().AsSelf().SingleInstance();
        builder.RegisterType<NpcMeshResolver>().AsSelf().SingleInstance();
        // NifTextureLoader removed — textures now loaded by GlTextureManager via OpenGL pipeline
        builder.RegisterType<RenderLogGate>().AsSelf().SingleInstance();
        builder.RegisterType<BsdFileParser>().AsSelf().SingleInstance();
        builder.RegisterType<BodyTriFileParser>().AsSelf().SingleInstance();
        builder.RegisterType<BodySlideDeformer>().AsSelf().SingleInstance();
        // Shared NIF parse + NpcMeshPaths cache; survives viewer disposal so
        // BodySlide preset switches don't pay the parse/resolve cost twice.
        builder.RegisterType<CharacterPreviewCache>().AsSelf().SingleInstance();
        // Every viewer SynthEBD creates gets the body-shape tooling (BodySlide morphs, key-vertex
        // picking, measurement overlays) attached at construction, so its views can bind to it
        // through HostData from the first frame.
        //
        // ExternallyOwned here and on the transient view models below: Autofac otherwise keeps
        // every disposable it creates from the root container until the container is disposed,
        // which for the UI is never. Each owner disposes what it creates instead.
        builder.RegisterType<VM_CharacterViewer>().AsSelf().ExternallyOwned()
            .OnActivated(e => BodyShapeViewerExtension.Attach(e.Instance,
                e.Context.Resolve<BodySlideDeformer>(),
                e.Context.Resolve<BodyTriFileParser>(),
                e.Context.Resolve<IRenderLogger>(),
                e.Context.Resolve<RenderLogGate>()));
        // Lazy attachment for viewers built outside the container (the offscreen renderer's
        // per-request viewers, reached from NpcRenderRequest.BeforeDraw).
        builder.RegisterBuildCallback(c => BodyShapeViewerExtension.Configure(
            () => c.Resolve<BodySlideDeformer>(),
            () => c.Resolve<BodyTriFileParser>(),
            () => c.Resolve<IRenderLogger>(),
            () => c.Resolve<RenderLogGate>()));

        // BodySlide Compare window VM. Transient (NOT SingleInstance): each Compare window
        // owns two live VM_CharacterViewer instances with their own GL contexts and disposes
        // them on close, so a shared instance would hand a second window two dead viewers.
        builder.RegisterType<VM_BodySlideCompare>().AsSelf().ExternallyOwned();

        // SynthEBD-side helpers for the viewer-host extension methods
        // (CharacterViewerSynthEbdExtensions). SynthEbdOsdLoader replaces the
        // viewer's old LoadOsdFilesForGroup; SynthEbdViewerHostStateRegistry
        // is the per-viewer state lookup the extension methods consult.
        //
        // Configure stores LAMBDAS rather than resolved instances: at build
        // time, SynthEbdOsdLoader's transitive dep IEnvironmentStateProvider
        // (StandaloneRunEnvironmentStateProvider in standalone mode) isn't
        // yet constructible because PatcherEnvironmentSourceProvider's
        // sourcePath argument isn't bound until the standalone bootstrap
        // completes. The lambdas resolve on first viewer construction, by
        // which time the environment is fully wired.
        builder.RegisterType<BodyNifSourceLocator>().AsSelf().SingleInstance();
        builder.RegisterBuildCallback(c => BodyShapeViewerExtension.ConfigureBodySource(() => c.Resolve<BodyNifSourceLocator>()));
        builder.RegisterType<SynthEbdOsdLoader>().AsSelf().SingleInstance();
        builder.RegisterBuildCallback(c => SynthEbdViewerHostStateRegistry.Configure(
            () => c.Resolve<SynthEbdOsdLoader>(),
            () => c.Resolve<FaceGenPreviewService>(),
            () => c.Resolve<Logger>()));

        // Fallback software preview (shown when GLWpfControl can't start — Wine/VM/RDP).
        // Same deferred-resolver pattern: the shared offscreen renderer is built lazily on
        // the first fallback render, from the very dependency set the live viewer uses.
        builder.RegisterBuildCallback(c => FallbackPreviewControllerRegistry.Configure(
            () => SkyRender.Character.Offscreen.NpcOffscreenRendererFactory.Create(
                c.Resolve<CharacterPreviewCache>(),
                c.Resolve<GameAssetResolver>(),
                c.Resolve<ICharacterViewerSettings>(),
                c.Resolve<RenderLogGate>(),
                c.Resolve<IRenderLogger>()),
            () => c.Resolve<IRenderLogger>()));
        builder.RegisterType<RaceMenuIniHandler>().AsSelf().SingleInstance();
        builder.RegisterType<DictionaryMapper>().AsSelf().SingleInstance();
        builder.RegisterType<AliasHandler>().AsSelf().SingleInstance();
        builder.RegisterType<BodyGenPreprocessing>().AsSelf().SingleInstance();
        builder.RegisterType<OBodyPreprocessing>().AsSelf().SingleInstance();
        builder.RegisterType<HeadPartPreprocessing>().AsSelf().SingleInstance();
        builder.RegisterType<UniqueNPCData>().AsSelf().SingleInstance();

        builder.RegisterType<_7ZipInterface>().AsSelf().SingleInstance();
        builder.RegisterType<ConfigInstaller>().AsSelf().SingleInstance();
        builder.RegisterType<MiscValidation>().AsSelf().SingleInstance();
        builder.RegisterType<RecordGenerator>().AsSelf().SingleInstance();
        builder.RegisterType<RecordPathParser>().AsSelf().SingleInstance();
        builder.RegisterType<FileDialogs>().AsSelf().SingleInstance();
        builder.RegisterType<Converters>().AsSelf().SingleInstance();
        builder.RegisterType<AttributeMatcher>().AsSelf().SingleInstance();
        builder.RegisterType<RecordIntellisense>().AsSelf().SingleInstance();
        builder.RegisterType<AssetPackValidator>().AsSelf().SingleInstance();
        builder.RegisterType<AutoAnnotationService>().AsSelf().SingleInstance();
        builder.RegisterType<SliderNameCatalog>().AsSelf().SingleInstance();
        builder.RegisterType<BodySlideSettingMigrator>().AsSelf().SingleInstance();
        builder.RegisterType<SliderCatalogLoader>().AsSelf().SingleInstance();
        builder.RegisterType<BodySlideGroupClassifier>().AsSelf().SingleInstance();
        builder.RegisterType<BodyTypeFingerprintScanner>().AsSelf().SingleInstance();
        builder.RegisterType<BodyTypeSliderExtractor>().AsSelf().SingleInstance();
        builder.RegisterType<EasyNPCProfileParser>().AsSelf().SingleInstance();
        builder.RegisterType<NPC2ProfileParser>().AsSelf().SingleInstance();

        //Patcher components
        builder.RegisterType<AssetAndBodyShapeSelector>().AsSelf().SingleInstance();
        builder.RegisterType<AssetSelector>().AsSelf().SingleInstance();
        builder.RegisterType<AssetDistributionSimulator>().AsSelf().SingleInstance();
        builder.RegisterType<AssetReplacerSelector>().AsSelf().SingleInstance();
        builder.RegisterType<BodyShapeCandidateValidator>().AsSelf().SingleInstance();
        builder.RegisterType<BodyGenSelector>().AsSelf().SingleInstance();
        builder.RegisterType<OBodySelector>().AsSelf().SingleInstance();
        builder.RegisterType<HeadPartSelector>().AsSelf().SingleInstance();
        builder.RegisterType<HeightPatcher>().AsSelf().SingleInstance();
        builder.RegisterType<VanillaBodyPathSetter>().AsSelf().SingleInstance();
        builder.RegisterType<VerboseLoggingNPCSelector>().AsSelf().SingleInstance();
        builder.RegisterType<ArmorPatcher>().AsSelf().SingleInstance();
        builder.RegisterType<SkinPatcher>().AsSelf().SingleInstance();
        builder.RegisterType<HeadPartAuxFunctions>().AsSelf().SingleInstance();
        builder.RegisterType<SurrogateNPCProvider>().AsSelf().SingleInstance();
        builder.RegisterType<AssetAssignmentJsonDictHandler>().AsSelf().SingleInstance();
        builder.RegisterType<FacePartCompliance>().AsSelf().SingleInstance();
        builder.RegisterType<FaceGenPatcher>().AsSelf().SingleInstance();
        builder.RegisterType<MO2SourceResolver>().AsSelf().SingleInstance();
        builder.RegisterType<VortexSourceResolver>().AsSelf().SingleInstance();
        builder.RegisterType<SourceResolverProvider>().AsSelf().SingleInstance();

        //Asset copiers
        builder.RegisterType<EBDScripts>().AsSelf().SingleInstance();
        builder.RegisterType<CommonScripts>().AsSelf().SingleInstance();
        builder.RegisterType<QuestInit>().AsSelf().SingleInstance();
        builder.RegisterType<JContainersDomain>().AsSelf().SingleInstance();

        //Misc / Deprecated
        builder.RegisterType<HardcodedRecordGenerator>().AsSelf().SingleInstance();

        // Non-singletons
        //UI
        builder.RegisterType<VM_AssetPack>().AsSelf().AsImplementedInterfaces().ExternallyOwned();
        builder.RegisterType<VM_AssetPresenter>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_AssetPackMiscMenu>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_AssetPackDirectReplacerMenu>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_AssetReplacerGroup>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_SubgroupPlaceHolder>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_Subgroup>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_SpecificNPCAssignment>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_ConsistencyAssignment>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_AttributeGroupMenu>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_AttributeGroup>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_BodyGenConfig>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_BodyGenGroupMappingMenu>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_BodyGenRacialMapping>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_BodyGenTemplateMenu>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_BodyGenTemplate>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_BodySlideExchange>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_HeightConfig>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_HeightAssignment>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_HeadPartPlaceHolder>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_HeadPart>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_HeadPartList>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_HeadPartAssignment>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_HeadPartCategoryRules>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_ConfigDistributionRules>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_BodyShapeDescriptor>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_BodyShapeDescriptorShell>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_BodyShapeDescriptorRules>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_BodyShapeDescriptorCreationMenu>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_BodyShapeDescriptorSelectionMenu>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_BodySlidePlaceHolder>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_BodySlideSetting>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_FilePathReplacementMenu>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_FilePathReplacement>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_NPCAttribute>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_NPCAttributeShell>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_NPCAttributeClass>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_NPCAttributeCustom>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_NPCAttributeFaceTexture>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_NPCAttributeFactions>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_NPCAttributeGroup>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_NPCAttributeKeyword>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_NPCAttributeMisc>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_NPCAttributeMod>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_NPCAttributeNPC>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_NPCAttributeRace>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_NPCAttributeSubExpression>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_NPCAttributeVoiceType>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_AttributeWeightModifier>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_AttributeValidator>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_Manifest>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_BlockedNPCPlaceHolder>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_BlockedNPC>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_BlockedPluginPlaceHolder>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_BlockedPlugin>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_RaceGroupingEditor>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_RaceGrouping>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_RaceAlias>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_LinkedNPCGroup>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_SpecificNPCAssignmentPlaceHolder>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_SpecificNPCAssignment.VM_MixInSpecificAssignment>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_DrafterArchiveContainer>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_7ZipInterface>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_AdditionalRecordTemplate>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_PositionalSubgroupContainerCollection>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_ConfigPathRemapper>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_ConfigInstaller>().AsSelf().ExternallyOwned();
        builder.RegisterType<VM_DestinationFolderSelector>().AsSelf().ExternallyOwned();
        builder.RegisterType<RemappedPath>().AsSelf();

        // DTOs with factories
        builder.RegisterType<CombinationLog>().AsSelf();
        builder.RegisterType<FlattenedAssetPack>().AsSelf();
        builder.RegisterType<FlattenedSubgroup>().AsSelf();
        builder.RegisterType<FlattenedReplacerGroup>().AsSelf();   
        builder.RegisterType<FilePathReplacementParsed>().AsSelf();

        // Internal types
        builder.RegisterType<NPCInfo>().AsSelf();

        //Misc
        builder.RegisterType<Mutagen.Bethesda.Skyrim.HeadPart>().AsSelf();
    }
}