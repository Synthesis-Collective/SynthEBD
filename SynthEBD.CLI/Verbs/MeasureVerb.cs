using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Autofac;
using Newtonsoft.Json;

namespace SynthEBD.CLI;

/// <summary>
/// CLI verb that fills or refreshes a body type's measurement cache by running the Auto-Annotation editor's own
/// Match Presets scan (<see cref="VM_BodyTypeProfileEditor.RunScanAsync"/>): slider-hash and fingerprint drops,
/// derivation from cached values, partial fills, the base-mesh check and the cache write are all the editor's.
///
/// <para><b>Why a window.</b> The scan measures through the character viewer, whose scene only commits on its GL
/// render thread, so a viewer with no GL surface never becomes measurable. The verb therefore shows the real
/// <c>MainWindow</c> (the same hosting as ui-screenshot) placed off-screen, opens OBody Settings, Body Type Profiles,
/// selects the body type and runs the scan. Like ui-screenshot it never calls <c>MainWindow_ViewModel.Init()</c>, so
/// no settings or rule file is written; the scan's own cache persist is the only write. Dialogs are suppressed and
/// answered No, so a body that doesn't match the profile's reference body cancels the scan (as declining does in the
/// GUI) instead of discarding the cache.</para>
/// </summary>
public static class MeasureVerb
{
    public class MeasureReport
    {
        public string Command { get; set; } = "measure";
        public string RuleFile { get; set; } = "";
        public string BodyType { get; set; } = "";
        /// <summary>(preset, weight) slices the scan covers: every scan-target preset at every default weight slot.</summary>
        public int TargetSlices { get; set; }
        /// <summary>Target slices that already held every enabled measurement before the scan.</summary>
        public int CompleteBefore { get; set; }
        public int CompleteAfter { get; set; }
        /// <summary>Target slices the scan filled or re-measured that now hold every enabled measurement.</summary>
        public int SlicesMeasured { get; set; }
        /// <summary>Target slices still missing a measurement after the scan.</summary>
        public int SlicesIncomplete { get; set; }
        public double ElapsedSeconds { get; set; }
        /// <summary>The editor's final scan status line.</summary>
        public string ScanStatus { get; set; } = "";
        public string CacheFile { get; set; } = "";
        public List<string> SuppressedDialogs { get; set; } = new();
    }

    public static async Task<int> RunAsync(CliOptions options, TextWriter resultWriter)
    {
        if (Application.Current is not UiHarnessApp)
        {
            Console.Error.WriteLine("measure: expected the UiHarnessApp application host.");
            return 2;
        }
        UiModeController.Instance.SuppressModeChangeWarnings = true;
        MessageWindow.SuppressAllDialogs = true;

        if (!CliBootstrapper.TryCreate(options, out var bootstrapper, out var failureReason) || bootstrapper == null)
        {
            Console.Error.WriteLine("Could not initialize the SynthEBD environment: " + failureReason);
            return 2;
        }

        using (bootstrapper)
        {
            var state = bootstrapper.PatcherState;
            var ruleSet = BodyTypeRuleCommon.Resolve(state, options.RuleFile, options.BodyType, out var error);
            if (ruleSet == null)
            {
                Console.Error.WriteLine(error);
                return 2;
            }
            if (!state.BodyTypeRuleSets.Contains(ruleSet))
            {
                Console.Error.WriteLine("measure works on rule files in the instance's Body Type Rules folder ("
                    + bootstrapper.Paths.BodyTypeRulesDirPath + "); " + ruleSet.FilePath + " is not one of them.");
                return 2;
            }
            if (ruleSet.MeasurementProfile == null || ruleSet.MeasurementProfile.Measurements.Count == 0)
            {
                Console.Error.WriteLine("Rule file " + ruleSet.FilePath + " has no measurements to scan.");
                return 2;
            }
            string bodyType = ruleSet.BodyTypeName;

            // Scan the requested file even when it isn't the active one: switch the selection in memory only,
            // before the view models load. Nothing saves settings in this verb, so the user's selection on disk
            // is untouched.
            var active = SettingsIO_BodyTypeRules.ResolveActive(state.OBodySettings, state.BodyTypeRuleSets, bodyType);
            if (!ReferenceEquals(active, ruleSet))
            {
                SettingsIO_BodyTypeRules.SetSelectedFileName(state.OBodySettings, bodyType, ruleSet.FileName);
                SettingsIO_BodyTypeRules.ApplyActiveRuleSetViews(state.OBodySettings, state.BodyTypeRuleSets);
                Console.Error.WriteLine("measure: scanning " + ruleSet.FileName + " in place of the active " + active?.FileName + " (this run only).");
            }

            var mainVM = bootstrapper.Container.Resolve<MainWindow_ViewModel>();
            var navPanel = bootstrapper.Container.Resolve<VM_NavPanel>();
            var oBodyVM = bootstrapper.Container.Resolve<VM_SettingsOBody>();
            var editor = oBodyVM.BodyTypeProfileEditorUI;

            var window = new MainWindow { DataContext = mainVM };
            window.ShowActivated = false;
            window.ShowInTaskbar = false;
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Width = options.WindowWidth;
            window.Height = options.WindowHeight;
            // Off every monitor: GL still renders into a shown window that is not on screen.
            window.Left = SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth + 200;
            window.Top = SystemParameters.VirtualScreenTop;
            var report = new MeasureReport { RuleFile = ruleSet.FilePath, BodyType = bodyType };
            try
            {
                window.Show();
                navPanel.ClickOB.Execute(null);
                await Pump(window);
                oBodyVM.ClickBodyTypeProfilesMenu.Execute(null!);
                await Pump(window);
                editor.SelectedBodyType = bodyType;
                await Pump(window);

                var profile = editor.SelectedProfile;
                if (profile == null || !string.Equals(profile.BodyTypeName, bodyType, StringComparison.OrdinalIgnoreCase))
                {
                    Console.Error.WriteLine("measure: the editor has no profile for body type \"" + bodyType + "\".");
                    return 2;
                }

                // The viewer initializes GL once its control is laid out and rendered; the scan itself waits for a
                // scene, and loads the preview NPC when none is loaded.
                var viewer = editor.CharacterViewer;
                var glWait = Stopwatch.StartNew();
                while (!viewer.IsGlInitialized && !viewer.RenderingUnavailable && glWait.Elapsed < TimeSpan.FromSeconds(60))
                {
                    await Task.Delay(100);
                }
                if (!viewer.IsGlInitialized)
                {
                    Console.Error.WriteLine("measure: the character viewer did not initialize OpenGL ("
                        + (viewer.RenderingUnavailable ? "rendering unavailable" : "timed out") + "); the scan needs a GL context.");
                    return 2;
                }

                var targets = TargetSlices(oBodyVM, bodyType, state.OBodySettings);
                var enabled = MeasurementMath.CachedMeasurementNames(profile.DumpToModel().Measurements);
                var completeBefore = targets.Where(t => IsComplete(profile, t, enabled)).ToHashSet();
                var before = targets.ToDictionary(t => t, t => Signature(profile, t));

                var sw = Stopwatch.StartNew();
                await editor.RunScanAsync();
                sw.Stop();

                var completeAfter = targets.Where(t => IsComplete(profile, t, enabled)).ToHashSet();
                report.TargetSlices = targets.Count;
                report.CompleteBefore = completeBefore.Count;
                report.CompleteAfter = completeAfter.Count;
                // Measured = complete now, and its entry changed: newly filled, partially filled, or re-measured after
                // the preset's sliders or a measurement definition changed.
                report.SlicesMeasured = completeAfter.Count(t => Signature(profile, t) != before[t]);
                report.SlicesIncomplete = targets.Count - completeAfter.Count;
                report.ElapsedSeconds = Math.Round(sw.Elapsed.TotalSeconds, 1);
                report.ScanStatus = editor.ScanStatus ?? "";
                var modelProfile = profile.DumpToModel();
                report.CacheFile = AutoAnnotationService.ResolveCacheFilePath(bootstrapper.Paths.MeasurementCacheDirPath, modelProfile) ?? "";
            }
            finally
            {
                window.Close();
                report.SuppressedDialogs = MessageWindow.DrainSuppressedDialogs();
            }

            if (options.Json)
            {
                resultWriter.WriteLine(JsonConvert.SerializeObject(report, Formatting.Indented));
            }
            else
            {
                resultWriter.WriteLine(report.BodyType + " (" + report.RuleFile + "): " + report.SlicesMeasured + " slice(s) measured in "
                    + report.ElapsedSeconds + " s; " + report.CompleteAfter + " of " + report.TargetSlices + " complete ("
                    + report.CompleteBefore + " before).");
                resultWriter.WriteLine("Scan status: " + report.ScanStatus);
                if (report.CacheFile.Length > 0) resultWriter.WriteLine("Cache: " + report.CacheFile);
                foreach (var dialog in report.SuppressedDialogs) resultWriter.WriteLine("Suppressed dialog: " + dialog);
            }
            return report.SlicesIncomplete == 0 && report.TargetSlices > 0 ? 0 : 1;
        }
    }

    private static async Task Pump(Window window) =>
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle).Task;

    /// <summary>The slices the editor's scan covers: every preset of the body type the BodySlides menu holds (hidden
    /// and disabled presets excluded, as in <c>VM_BodyTypeProfileEditor.IsScanTarget</c>) at every default weight slot.</summary>
    private static List<(string Label, Gender Gender, int Weight)> TargetSlices(VM_SettingsOBody oBodyVM, string bodyType, Settings_OBody settings)
    {
        var weights = settings?.DefaultWeightSlots?.ToList() is { Count: > 0 } w ? w : new List<int> { 0, 100 };
        var slices = new List<(string, Gender, int)>();
        void AddFrom(IEnumerable<VM_BodySlidePlaceHolder> placeholders, Gender gender)
        {
            foreach (var ph in placeholders)
            {
                if (ph?.AssociatedModel == null || ph.IsHiddenAndDisabled) continue;
                if (!string.Equals(ph.AssociatedModel.SliderGroup, bodyType.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
                foreach (var weight in weights) slices.Add((ph.AssociatedModel.Label ?? "", gender, weight));
            }
        }
        AddFrom(oBodyVM.BodySlidesUI.BodySlidesFemale, Gender.Female);
        AddFrom(oBodyVM.BodySlidesUI.BodySlidesMale, Gender.Male);
        return slices;
    }

    /// <summary>A slice's cache entry as text (slider hash plus every value), to tell whether the scan touched it.</summary>
    private static string Signature(VM_BodyTypeProfile profile, (string Label, Gender Gender, int Weight) slice)
    {
        if (!profile.MeasurementCache.TryGetValue(slice, out var entry) || entry == null) return "";
        return entry.PresetSliderHash + "|" + string.Join(";", entry.Measurements.OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => kv.Key + "=" + (kv.Value?.ToString("R", System.Globalization.CultureInfo.InvariantCulture) ?? "null")));
    }

    private static bool IsComplete(VM_BodyTypeProfile profile, (string Label, Gender Gender, int Weight) slice, HashSet<string> enabled)
        => profile.MeasurementCache.TryGetValue(slice, out var entry) && entry != null
           && enabled.All(name => entry.Measurements.ContainsKey(name));
}
