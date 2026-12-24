using Mutagen.Bethesda;
using Mutagen.Bethesda.FormKeys.SkyrimSE;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Skyrim;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace SynthEBD;

/// <summary>
/// Builds the Papyrus-script plumbing that applies SynthEBD face textures at runtime: the toggle/keyword
/// records, the cloaking spell + magic effect carrying the <c>SynthEBDFaceTextureScript</c> (configured for
/// the detected Skyrim/SKSE flavor), and copying the compiled .pex into the output. Part of the asset-patching
/// script-output stage; used when running in script (non-NIF) mode.
/// </summary>
public class FaceTextureScriptWriter
{
    private readonly IEnvironmentStateProvider _environmentProvider;
    private readonly PatcherState _patcherState;
    private readonly Logger _logger;
    private readonly SynthEBDPaths _paths;
    private readonly PatcherIO _patcherIO;
    public FaceTextureScriptWriter(IEnvironmentStateProvider environmentProvider, PatcherState patcherState, Logger logger, SynthEBDPaths paths, PatcherIO patcherIO)
    {
        _environmentProvider = environmentProvider;
        _patcherState = patcherState;
        _logger = logger;
        _paths = paths;
        _patcherIO = patcherIO;
    }

    /// <summary>
    /// Creates and returns the face-texture control records added to <paramref name="outputMod"/>: the
    /// "SynthEBDProcessFace" keyword, a global enabling the script (off in legacy EBD mode), and a verbose-mode
    /// global, all seeded from the texture/mesh settings.
    /// </summary>
    public (Keyword, GlobalShort, GlobalShort) InitializeToggleRecords(ISkyrimMod outputMod)
    {
        Keyword synthEBDFaceKW = outputMod.Keywords.AddNew();
        synthEBDFaceKW.EditorID = "SynthEBDProcessFace";
        var gEnableFaceTextureScript = outputMod.Globals.AddNewShort();
        gEnableFaceTextureScript.EditorID = "SynthEBD_FaceTextureScriptActive";
        gEnableFaceTextureScript.Data = Convert.ToInt16(!_patcherState.TexMeshSettings.bLegacyEBDMode);
        var gFaceTextureVerboseMode = outputMod.Globals.AddNewShort();
        gFaceTextureVerboseMode.EditorID = "SynthEBD_FaceTextureVerboseMode";
        gFaceTextureVerboseMode.Data = Convert.ToInt16(_patcherState.TexMeshSettings.bNewEBDModeVerbose);
        return (synthEBDFaceKW, gEnableFaceTextureScript, gFaceTextureVerboseMode);
    }

    /// <summary>
    /// Creates the constant-effect ability spell (and its script-archetype magic effect) that runs the face
    /// texture script, wiring up the keyword, enable/verbose globals, player reference, and custom trigger event
    /// names (capped at 128 due to the Papyrus array limit). The script's <c>ScriptEditorIdMode</c> property is
    /// set per Skyrim release / SKSE / PO3 settings. Returns the created spell. Logs errors if the player
    /// reference cannot be resolved or the trigger-event cap is exceeded.
    /// </summary>
    public Spell CreateSynthEBDFaceTextureSpell(ISkyrimMod outputMod, Keyword kFaceTextureKeyword, GlobalShort gEnableFaceTextureScript, GlobalShort gFaceTextureVerboseMode, List<string> customEventNames)
    {
        // create MGEF first
        MagicEffect MGEFFixFaceTexture = outputMod.MagicEffects.AddNew();

        // create Spell (needed for MGEF script)
        Spell SPELFixFaceTexture = outputMod.Spells.AddNew();

        MGEFFixFaceTexture.EditorID = "SynthEBDFaceTextureMGEF";
        MGEFFixFaceTexture.Name = "Applies face texture to NPC";
        MGEFFixFaceTexture.Flags |= MagicEffect.Flag.HideInUI;
        MGEFFixFaceTexture.Flags |= MagicEffect.Flag.NoDeathDispel;
        MGEFFixFaceTexture.Archetype = new MagicEffectArchetype()
        {
            Type = MagicEffectArchetype.TypeEnum.Script
        };
        MGEFFixFaceTexture.TargetType = TargetType.Self;
        MGEFFixFaceTexture.CastType = CastType.ConstantEffect;
        MGEFFixFaceTexture.VirtualMachineAdapter = new VirtualMachineAdapter();

        ScriptEntry scriptApplyFaceTexture = new ScriptEntry() { Name = "SynthEBDFaceTextureScript" };

        ScriptObjectProperty loaderQuestActiveProperty = new() { Name = "SynthEBDFaceTextureKeyword", Flags = ScriptProperty.Flag.Edited };
        loaderQuestActiveProperty.Object.SetTo(kFaceTextureKeyword);
        scriptApplyFaceTexture.Properties.Add(loaderQuestActiveProperty);

        ScriptObjectProperty scriptActiveProperty = new() { Name = "FaceTextureScriptActive", Flags = ScriptProperty.Flag.Edited };
        scriptActiveProperty.Object.SetTo(gEnableFaceTextureScript);
        scriptApplyFaceTexture.Properties.Add(scriptActiveProperty);

        ScriptObjectProperty verboseModeProperty = new() { Name = "VerboseMode", Flags = ScriptProperty.Flag.Edited };
        verboseModeProperty.Object.SetTo(gFaceTextureVerboseMode);
        scriptApplyFaceTexture.Properties.Add(verboseModeProperty);

        ScriptObjectProperty playerRefProperty = new();
        playerRefProperty.Name = "PlayerREF";
        playerRefProperty.Flags = ScriptProperty.Flag.Edited;
        bool player = FormKey.TryFactory("000014:Skyrim.esm", out FormKey playerRefFK);
        if (player)
        {
            playerRefProperty.Object.SetTo(playerRefFK);
        }
        else
        {
            _logger.LogError("Could not obtain player reference");
        }
        scriptApplyFaceTexture.Properties.Add(playerRefProperty);

        // Leave the property out when there are no events: the game rejects an empty array ("the value is the
        // incorrect type") and logs that once per affected NPC. The script reads the unset property as no events.
        if (customEventNames.Count > 0)
        {
            ScriptStringListProperty customTriggerEventsProperty = new();
            customTriggerEventsProperty.Name = "TriggerEventNames";
            for (int i = 0; i < customEventNames.Count; i++)
            {
                if (i == 128)
                {
                    _logger.LogError("Only the first 128 trigger events for the Face Texture Script will be used due to Papyrus array size limit");
                    break;
                }
                customTriggerEventsProperty.Data.Add(customEventNames[i]);
            }
            scriptApplyFaceTexture.Properties.Add(customTriggerEventsProperty);
        }

        ScriptObjectProperty faceTextureSpellProperty = new() { Name = "SynthEBDFaceTextureSpell", Flags = ScriptProperty.Flag.Edited };
        faceTextureSpellProperty.Object.SetTo(SPELFixFaceTexture);
        scriptApplyFaceTexture.Properties.Add(faceTextureSpellProperty);
        
        ScriptStringProperty scriptEditorIdModeProperty = new() { Name = "ScriptEditorIdMode", Flags = ScriptProperty.Flag.Edited };
        
        if ((_environmentProvider.SkyrimVersion == Mutagen.Bethesda.Skyrim.SkyrimRelease.SkyrimSE && !_patcherState.TexMeshSettings.bFixedScriptsOldSKSEversion) || _environmentProvider.SkyrimVersion == Mutagen.Bethesda.Skyrim.SkyrimRelease.EnderalSE)
        {
            scriptEditorIdModeProperty.Data = "ModernSKSE";
        }
        else if (_environmentProvider.SkyrimVersion == Mutagen.Bethesda.Skyrim.SkyrimRelease.SkyrimVR && _patcherState.TexMeshSettings.bPO3ModeForVR)
        {
            scriptEditorIdModeProperty.Data = "PO3";
        }
        else
        {
            scriptEditorIdModeProperty.Data = "OldSKSE";
        }

        scriptApplyFaceTexture.Properties.Add(scriptEditorIdModeProperty);

        MGEFFixFaceTexture.VirtualMachineAdapter.Scripts.Add(scriptApplyFaceTexture);

        // Edit Spell
        SPELFixFaceTexture.EditorID = "SynthEBDFaceTextureSPEL";
        SPELFixFaceTexture.Name = "Applies face texture to NPC";
        SPELFixFaceTexture.CastType = CastType.ConstantEffect;
        SPELFixFaceTexture.TargetType = TargetType.Self;
        SPELFixFaceTexture.Type = SpellType.Ability;
        SPELFixFaceTexture.EquipmentType.SetTo(Skyrim.EquipType.EitherHand);

        Effect faceTextureShellEffect = new Effect();
        faceTextureShellEffect.BaseEffect.SetTo(MGEFFixFaceTexture);
        faceTextureShellEffect.Data = new EffectData();
        SPELFixFaceTexture.Effects.Add(faceTextureShellEffect);

        return SPELFixFaceTexture;
    }

    /// <summary>
    /// Copies the compiled SynthEBDFaceTextureScript.pex from the internal data folder to the output's
    /// Scripts directory.
    /// </summary>
    public void CopyFaceTextureScript()
    {
        string sourcePath = Path.Combine(_environmentProvider.InternalDataPath, "EBD Code", "SynthEBD Face Texture", "SynthEBDFaceTextureScript.pex");
        string destPath = Path.Combine(_paths.OutputDataFolder, "Scripts", "SynthEBDFaceTextureScript.pex");
        _patcherIO.TryCopyResourceFile(sourcePath, destPath, _logger);
    }
}
