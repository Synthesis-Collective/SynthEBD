using FluentAssertions;
using Mutagen.Bethesda;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Cache;
using Mutagen.Bethesda.Plugins.Order;
using Mutagen.Bethesda.Skyrim;
using Noggog;
using Xunit;

namespace SynthEBD.Tests;

/// <summary>
/// <see cref="FaceTextureScriptWriter.CreateSynthEBDFaceTextureSpell"/>'s <c>TriggerEventNames</c> property. The
/// game rejects an empty array property and logs an error for every affected NPC, so an empty event list must leave
/// the property out.
/// </summary>
public class FaceTextureScriptWriterTests
{
    private static IScriptEntry WriteScript(params string[] events)
    {
        var mod = new SkyrimMod(ModKey.FromNameAndExtension("Test.esp"), SkyrimRelease.SkyrimSE);
        var state = new PatcherState { TexMeshSettings = new Settings_TexMesh() };
        var writer = new FaceTextureScriptWriter(new StubEnvironmentProvider(), state, null!, null!, null!);
        var (keyword, active, verbose) = writer.InitializeToggleRecords(mod);
        writer.CreateSynthEBDFaceTextureSpell(mod, keyword, active, verbose, events.ToList());
        return mod.MagicEffects.Single().VirtualMachineAdapter!.Scripts.Single();
    }

    [Fact]
    public void NoEvents_LeavesThePropertyOut()
    {
        var names = WriteScript().Properties.Select(p => p.Name).ToList();

        names.Should().NotContain("TriggerEventNames");
        names.Should().Contain(new[] { "SynthEBDFaceTextureKeyword", "PlayerREF", "SynthEBDFaceTextureSpell", "ScriptEditorIdMode" });
    }

    [Fact]
    public void Events_AreWrittenInOrder()
    {
        WriteScript("First", "Second").Properties.OfType<ScriptStringListProperty>()
            .Single(p => p.Name == "TriggerEventNames").Data.Should().Equal("First", "Second");
    }

    private sealed class StubEnvironmentProvider : IEnvironmentStateProvider
    {
        public ILoadOrderGetter<IModListingGetter<ISkyrimModGetter>> LoadOrder => throw new NotImplementedException();
        public ILinkCache<ISkyrimMod, ISkyrimModGetter> LinkCache => throw new NotImplementedException();
        public DirectoryPath ExtraSettingsDataPath => throw new NotImplementedException();
        public DirectoryPath InternalDataPath => throw new NotImplementedException();
        public DirectoryPath DataFolderPath { get; set; }
        public EnvironmentMode RunMode => throw new NotImplementedException();
        public LogMode LoggerMode => throw new NotImplementedException();
        public string LogFolderPath => throw new NotImplementedException();
        public string OutputModName { get; set; } = string.Empty;
        public SkyrimRelease SkyrimVersion => SkyrimRelease.SkyrimSE;
        public string CreationClubListingsFilePath => throw new NotImplementedException();
        public string LoadOrderFilePath => throw new NotImplementedException();
        public List<string> StartUpLog { get; set; } = new();
    }
}
