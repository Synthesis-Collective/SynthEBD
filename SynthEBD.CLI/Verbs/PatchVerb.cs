using System.IO;
using Autofac;
using Newtonsoft.Json;
using Noggog;

namespace SynthEBD.CLI;

/// <summary>
/// CLI verb that runs the real patcher (<see cref="Patcher.RunPatcher"/>) with the loaded settings: the Run button,
/// headless. Follows <c>VM_RunButton.ClickRun</c>: pre-run validation, the body shape annotation check, then the
/// patcher on a background task. Settings are never written back, so consistency assignments made by the run are not
/// saved.
///
/// <para>An output folder is required (<c>--out</c>, or the one in General Settings). The GUI's last resort of
/// writing into the game's Data folder is refused here. As in the GUI, the patcher first deletes the script output
/// subfolders (<see cref="OutputFolderGuard.ClearedSubfolders"/>) of the output folder.</para>
/// </summary>
public static class PatchVerb
{
    public class PatchReport
    {
        public string Command { get; set; } = "patch";
        public bool Success { get; set; }
        public string? Failure { get; set; }
        public string OutputFolder { get; set; } = "";
        public string OutputPlugin { get; set; } = "";
        public double Seconds { get; set; }
        /// <summary>Every file in the output folder that this run wrote, relative to it.</summary>
        public List<string> FilesWritten { get; set; } = new();
        /// <summary>Dialogs the GUI would have shown; each was answered OK or No.</summary>
        public List<string> SuppressedDialogs { get; set; } = new();
    }

    public static async Task<int> RunAsync(CliOptions options, TextWriter resultWriter)
    {
        // A dialog would hang a console run.
        MessageWindow.SuppressAllDialogs = true;

        if (!CliBootstrapper.TryCreate(options, out var bootstrapper, out var failureReason) || bootstrapper == null)
        {
            Console.Error.WriteLine("Could not initialize the SynthEBD environment: " + failureReason);
            return 2;
        }

        using (bootstrapper)
        {
            var container = bootstrapper.Container;
            var state = bootstrapper.PatcherState;

            var outputFolder = options.OutPath ?? state.GeneralSettings.OutputDataFolder;
            if (outputFolder.IsNullOrWhitespace())
            {
                Console.Error.WriteLine("No output folder: pass --out <dir>, or set one in General Settings.");
                return 2;
            }
            outputFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(outputFolder));
            if (string.Equals(outputFolder, Path.TrimEndingDirectorySeparator(Path.GetFullPath(bootstrapper.EnvironmentProvider.DataFolderPath)),
                    StringComparison.OrdinalIgnoreCase))
            {
                Console.Error.WriteLine("The output folder is the game's Data folder. Pass a different one with --out.");
                return 2;
            }

            // Resolve the patcher before setting the output folder: constructing its graph resets
            // SynthEBDPaths.OutputDataFolder. The settings value is pinned too, as RunPatcher falls back to it.
            var patcher = container.Resolve<Patcher>();
            bootstrapper.Paths.OutputDataFolder = outputFolder;
            state.GeneralSettings.OutputDataFolder = outputFolder;

            var report = new PatchReport
            {
                OutputFolder = outputFolder,
                OutputPlugin = bootstrapper.EnvironmentProvider.OutputMod.ModKey.FileName,
            };

            if (!Validate(container, state))
            {
                report.Failure = "Pre-run validation failed; see the log.";
                Finish(report, options, resultWriter);
                return 1;
            }

            // Validation (when enabled) reports this per config; without the templates a run still "finishes", but the
            // assigned NPCs get no records.
            var missingTemplates = MissingRecordTemplates(state);
            if (missingTemplates.Any())
            {
                report.Failure = "Record template plugin(s) not found in " + bootstrapper.Paths.RecordTemplatesDirPath + ": "
                    + string.Join(", ", missingTemplates);
                Finish(report, options, resultWriter);
                return 1;
            }

            Directory.CreateDirectory(outputFolder);
            var started = DateTime.UtcNow;
            await Task.Run(() => patcher.RunPatcher());
            report.Seconds = Math.Round((DateTime.UtcNow - started).TotalSeconds, 1);

            // File times can be coarser than the clock, hence the margin.
            var cutoff = started.AddSeconds(-2);
            report.FilesWritten = Directory.EnumerateFiles(outputFolder, "*", SearchOption.AllDirectories)
                .Where(f => File.GetLastWriteTimeUtc(f) >= cutoff || File.GetCreationTimeUtc(f) >= cutoff)
                .Select(f => Path.GetRelativePath(outputFolder, f))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList();

            // WritePatch logs a failed write instead of throwing, so the plugin itself is the evidence.
            report.Success = report.FilesWritten.Contains(report.OutputPlugin, StringComparer.OrdinalIgnoreCase);
            if (!report.Success)
            {
                report.Failure = "The patcher finished but did not write " + report.OutputPlugin + "; see the log.";
            }
            Finish(report, options, resultWriter);
            return report.Success ? 0 : 1;
        }
    }

    /// <summary>The checks the Run button makes before patching.</summary>
    private static bool Validate(IContainer container, PatcherState state)
    {
        if (!container.Resolve<PreRunValidation>().ValidatePatcherState()) return false;

        var misc = container.Resolve<MiscValidation>();
        return state.GeneralSettings.BodySelectionMode switch
        {
            BodyShapeSelectionMode.BodySlide => misc.VerifyBodySlideAnnotations(state.OBodySettings),
            BodyShapeSelectionMode.BodyGen => misc.VerifyBodyGenAnnotations(state.AssetPacks, state.BodyGenConfigs),
            _ => true,
        };
    }

    /// <summary>Plugins that the selected configs' default or additional record templates come from and that were not
    /// loaded.</summary>
    private static List<string> MissingRecordTemplates(PatcherState state)
    {
        if (!state.GeneralSettings.bChangeMeshesOrTextures) return new();

        var loaded = state.RecordTemplatePlugins.Select(p => p.ModKey).ToHashSet();
        return state.AssetPacks
            .Where(p => state.TexMeshSettings.SelectedAssetPacks.Contains(p.GroupName))
            .SelectMany(p => p.AdditionalRecordTemplateAssignments.Select(a => a.TemplateNPC).Append(p.DefaultRecordTemplate))
            .Where(fk => !fk.IsNull && !loaded.Contains(fk.ModKey))
            .Select(fk => fk.ModKey.FileName.String)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static void Finish(PatchReport report, CliOptions options, TextWriter writer)
    {
        report.SuppressedDialogs = MessageWindow.DrainSuppressedDialogs().ToList();
        if (options.Json)
        {
            writer.WriteLine(JsonConvert.SerializeObject(report, Formatting.Indented));
            return;
        }

        writer.WriteLine(report.Success
            ? "Patched in " + report.Seconds + " s: " + report.FilesWritten.Count + " file(s) written to " + report.OutputFolder
            : "Patching failed: " + report.Failure);
        foreach (var dialog in report.SuppressedDialogs)
        {
            writer.WriteLine("  Suppressed dialog: " + dialog);
        }
    }
}
