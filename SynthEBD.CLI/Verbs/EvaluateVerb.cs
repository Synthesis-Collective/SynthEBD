using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;

namespace SynthEBD.CLI;

/// <summary>
/// CLI verb that classifies every cached measurement slice of a body type with a rule file, through the app's own
/// engine (<see cref="RuleFileEvaluation"/> over <see cref="AutoAnnotationEngine.DeriveForSlot"/>), and optionally
/// compares the result with a second rule file on the same measurements. Read-only: no rule file or cache is
/// written.
/// </summary>
public static class EvaluateVerb
{
    public class EvaluateReport
    {
        public string Command { get; set; } = "evaluate";
        public string RuleFile { get; set; } = "";
        public string BodyType { get; set; } = "";
        public string CacheFile { get; set; } = "";
        public bool RespectManual { get; set; }
        public int SliceCount { get; set; }
        public List<RuleFileEvaluation.SkippedSlice> Skipped { get; set; } = new();
        public List<RuleFileEvaluation.SliceLabels> Slices { get; set; } = new();
    }

    public class CompareReport
    {
        public string Command { get; set; } = "evaluate";
        public string RuleFile { get; set; } = "";
        public string AgainstFile { get; set; } = "";
        public string BodyType { get; set; } = "";
        public string CacheFile { get; set; } = "";
        public bool RespectManual { get; set; }
        /// <summary>Cached slices neither run could classify (preset missing or edited since measuring).</summary>
        public int SkippedSlices { get; set; }
        public int ComparedSlices { get; set; }
        public int DifferingSlices { get; set; }
        public List<string> OnlyInRuleFile { get; set; } = new();
        public List<string> OnlyInAgainstFile { get; set; } = new();
        /// <summary>Label changes from the --against file (old) to the --rule-file (new), by category.</summary>
        public List<RuleFileEvaluation.LabelChange> Changes { get; set; } = new();
    }

    private static readonly JsonSerializerSettings JsonSettings = new()
    {
        Formatting = Formatting.Indented,
        Converters = { new StringEnumConverter() },
    };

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
            if (ruleSet?.MeasurementProfile == null)
            {
                Console.Error.WriteLine(ruleSet == null ? error : "Rule file " + ruleSet.FilePath + " has no measurement profile.");
                return Task.FromResult(2);
            }
            string bodyType = ruleSet.BodyTypeName;

            BodyTypeRuleSet? against = null;
            if (options.CompareAgainst)
            {
                against = BodyTypeRuleCommon.Resolve(state, options.AgainstFile, bodyType, out error);
                if (against?.MeasurementProfile == null)
                {
                    Console.Error.WriteLine(against == null ? error : "Rule file " + against.FilePath + " has no measurement profile.");
                    return Task.FromResult(2);
                }
                if (!string.Equals(against.BodyTypeName, bodyType, StringComparison.OrdinalIgnoreCase))
                {
                    Console.Error.WriteLine("--against targets body type \"" + against.BodyTypeName + "\", not \"" + bodyType + "\".");
                    return Task.FromResult(2);
                }
            }

            // Both runs read the same measurements: the cache of --cache-from, else of the rule file itself (a copy
            // made with the Misc menu's Duplicate keeps the original's Id and Name, so it shares that cache).
            var cacheOwner = ruleSet;
            if (options.CacheFrom != null)
            {
                cacheOwner = BodyTypeRuleCommon.Resolve(state, options.CacheFrom, bodyType, out error)!;
                if (cacheOwner?.MeasurementProfile == null)
                {
                    Console.Error.WriteLine(cacheOwner == null ? error : "Rule file " + cacheOwner.FilePath + " has no measurement profile.");
                    return Task.FromResult(2);
                }
            }
            var cachePath = AutoAnnotationService.ResolveCacheFilePath(bootstrapper.Paths.MeasurementCacheDirPath, cacheOwner.MeasurementProfile!);
            if (cachePath == null)
            {
                Console.Error.WriteLine("No measurement cache for " + cacheOwner.FilePath + " in " + bootstrapper.Paths.MeasurementCacheDirPath
                    + ". Run measure first, or pass --cache-from with the rule file whose cache to read.");
                return Task.FromResult(2);
            }

            var lookup = BodyTypeRuleCommon.PresetLookup(state.OBodySettings);
            var result = Run(ruleSet, cachePath, lookup, options.RespectManual);
            Console.Error.WriteLine("Classified " + result.Slices.Count + " cached slice(s) with " + ruleSet.FileName
                + " (" + result.Skipped.Count + " skipped) from " + cachePath + ".");

            if (against == null)
            {
                var report = new EvaluateReport
                {
                    RuleFile = ruleSet.FilePath,
                    BodyType = bodyType,
                    CacheFile = cachePath,
                    RespectManual = options.RespectManual,
                    SliceCount = result.Slices.Count,
                    Skipped = result.Skipped,
                    Slices = result.Slices,
                };
                if (options.Json) resultWriter.WriteLine(JsonConvert.SerializeObject(report, JsonSettings));
                else WriteText(report, resultWriter);
                return Task.FromResult(0);
            }

            var baseline = Run(against, cachePath, lookup, options.RespectManual);
            var comparison = RuleFileEvaluation.Compare(result, baseline);
            var compareReport = new CompareReport
            {
                RuleFile = ruleSet.FilePath,
                AgainstFile = against.FilePath,
                BodyType = bodyType,
                CacheFile = cachePath,
                RespectManual = options.RespectManual,
                SkippedSlices = result.Skipped.Count,
                ComparedSlices = comparison.ComparedSlices,
                DifferingSlices = comparison.DifferingSlices,
                OnlyInRuleFile = comparison.OnlyInCandidate,
                OnlyInAgainstFile = comparison.OnlyInBaseline,
                Changes = comparison.Changes,
            };
            if (options.Json) resultWriter.WriteLine(JsonConvert.SerializeObject(compareReport, JsonSettings));
            else WriteText(compareReport, resultWriter);
            bool identical = comparison.DifferingSlices == 0 && comparison.OnlyInCandidate.Count == 0 && comparison.OnlyInBaseline.Count == 0;
            return Task.FromResult(identical ? 0 : 1);
        }
    }

    private static RuleFileEvaluation.Result Run(BodyTypeRuleSet ruleSet, string cachePath,
        Func<string, Gender, BodySlideSetting?> lookup, bool respectManual)
    {
        var cache = AutoAnnotationService.ReadCacheEntries(cachePath, ruleSet.MeasurementProfile!, Console.Error.WriteLine);
        return RuleFileEvaluation.Evaluate(ruleSet.MeasurementProfile!, cache, lookup, respectManual);
    }

    private static void WriteText(EvaluateReport report, TextWriter writer)
    {
        writer.WriteLine(report.SliceCount + " slice(s) classified with " + report.RuleFile);
        foreach (var slice in report.Slices)
        {
            writer.WriteLine("  " + slice.PresetLabel + " (" + slice.Gender + ") @" + slice.Weight + ": "
                + string.Join(" | ", slice.Labels.Select(kv => kv.Key + "=" + string.Join("/", kv.Value)))
                + (slice.UnevaluableCategories.Count > 0 ? "  [not evaluable: " + string.Join(", ", slice.UnevaluableCategories) + "]" : ""));
        }
        if (report.Skipped.Count > 0)
        {
            writer.WriteLine();
            writer.WriteLine(report.Skipped.Count + " slice(s) skipped:");
            foreach (var group in report.Skipped.GroupBy(s => s.Reason))
            {
                writer.WriteLine("  " + group.Key + ": " + group.Count());
            }
        }
    }

    private static void WriteText(CompareReport report, TextWriter writer)
    {
        writer.WriteLine(report.RuleFile + " vs " + report.AgainstFile);
        writer.WriteLine(report.ComparedSlices + " slice(s) compared, " + report.DifferingSlices + " with differing labels"
            + (report.SkippedSlices > 0 ? ", " + report.SkippedSlices + " skipped" : "") + ".");
        foreach (var category in report.Changes.GroupBy(c => c.Category))
        {
            writer.WriteLine();
            writer.WriteLine(category.Key + ":");
            foreach (var change in category)
            {
                writer.WriteLine("  " + change.Old + " -> " + change.New + ": " + change.Count);
            }
        }
        if (report.OnlyInRuleFile.Count + report.OnlyInAgainstFile.Count > 0)
        {
            writer.WriteLine();
            writer.WriteLine("Classified by only one file: " + report.OnlyInRuleFile.Count + " (rule file), "
                + report.OnlyInAgainstFile.Count + " (--against file).");
        }
    }
}
