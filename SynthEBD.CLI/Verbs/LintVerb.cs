using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;

namespace SynthEBD.CLI;

/// <summary>
/// CLI verb that runs <see cref="BodyTypeRuleLinter"/> on a body-type rule file: dangling references, routes that
/// can never match, conditions on disabled measurements, redundant conditions and routes, content no rule reads,
/// and Left/Right names on the wrong side. Descriptor references are checked against the user's descriptor
/// catalog, Slider conditions against the body type's slider catalog plus its installed presets. Read-only.
/// </summary>
public static class LintVerb
{
    public class LintReport
    {
        public string Command { get; set; } = "lint";
        public string RuleFile { get; set; } = "";
        public string BodyType { get; set; } = "";
        public int ErrorCount { get; set; }
        public int WarningCount { get; set; }
        public int InfoCount { get; set; }
        public List<BodyTypeRuleLinter.Finding> Findings { get; set; } = new();
    }

    public static Task<int> RunAsync(CliOptions options, TextWriter resultWriter)
    {
        if (!CliBootstrapper.TryCreate(options, out var bootstrapper, out var failureReason) || bootstrapper == null)
        {
            Console.Error.WriteLine("Could not initialize the SynthEBD environment: " + failureReason);
            return Task.FromResult(2);
        }

        using (bootstrapper)
        {
            var state = bootstrapper.PatcherState;
            var ruleSet = BodyTypeRuleCommon.Resolve(state, options.RuleFile, options.BodyType, out var error);
            if (ruleSet == null)
            {
                Console.Error.WriteLine(error);
                return Task.FromResult(2);
            }

            var findings = BodyTypeRuleLinter.Lint(ruleSet, BuildContext(state, ruleSet.BodyTypeName))
                .OrderByDescending(f => f.Severity)
                .ThenBy(f => f.Code, StringComparer.Ordinal)
                .ThenBy(f => f.Subject, StringComparer.Ordinal)
                .ToList();
            var report = new LintReport
            {
                RuleFile = ruleSet.FilePath,
                BodyType = ruleSet.BodyTypeName,
                ErrorCount = findings.Count(f => f.Severity == BodyTypeRuleLinter.Severity.Error),
                WarningCount = findings.Count(f => f.Severity == BodyTypeRuleLinter.Severity.Warning),
                InfoCount = findings.Count(f => f.Severity == BodyTypeRuleLinter.Severity.Info),
                Findings = findings,
            };

            if (options.Json)
            {
                resultWriter.WriteLine(JsonConvert.SerializeObject(report, Formatting.Indented, new StringEnumConverter()));
            }
            else
            {
                WriteText(report, resultWriter);
            }
            return Task.FromResult(report.ErrorCount > 0 ? 1 : 0);
        }
    }

    /// <summary>The descriptor catalog (Category, Value) pairs and the slider names known for
    /// <paramref name="bodyType"/>. Sliders: the registry's resolved catalog plus every slider an installed preset of
    /// the body type sets; null (unchecked) when neither has any.</summary>
    private static BodyTypeRuleLinter.Context BuildContext(PatcherState state, string bodyType)
    {
        var settings = state.OBodySettings;
        var descriptors = new HashSet<(string, string)>();
        foreach (var shell in settings?.TemplateDescriptors ?? new())
        {
            foreach (var d in shell?.Descriptors ?? new())
            {
                if (shell?.Category != null && d?.ID?.Value != null) descriptors.Add((shell.Category, d.ID.Value));
            }
        }

        var sliders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entry = settings?.BodyTypeRegistry?.FirstOrDefault(e => string.Equals(e?.Name, bodyType, StringComparison.OrdinalIgnoreCase));
        if (entry?.ResolvedSliders != null) sliders.UnionWith(entry.ResolvedSliders);
        foreach (var preset in (settings?.BodySlidesFemale ?? new()).Concat(settings?.BodySlidesMale ?? new()))
        {
            if (preset != null && string.Equals(preset.SliderGroup, bodyType, StringComparison.OrdinalIgnoreCase))
                sliders.UnionWith(preset.SliderValues.Keys);
        }

        return new BodyTypeRuleLinter.Context
        {
            CatalogDescriptors = descriptors,
            KnownSliders = sliders.Count > 0 ? sliders : null,
        };
    }

    private static void WriteText(LintReport report, TextWriter writer)
    {
        writer.WriteLine(report.RuleFile + " (" + report.BodyType + "): " + report.ErrorCount + " error(s), "
            + report.WarningCount + " warning(s), " + report.InfoCount + " note(s).");
        foreach (var f in report.Findings)
        {
            writer.WriteLine("  " + f.Severity.ToString().ToUpperInvariant() + " " + f.Code + " - " + f.Subject + ": " + f.Message);
        }
    }
}
