using System.IO;

namespace SynthEBD.CLI;

/// <summary>Shared lookups for the body-type-rule verbs (measure, evaluate, lint): which rule file an argument
/// names, and the installed presets a cached slice belongs to.</summary>
public static class BodyTypeRuleCommon
{
    /// <summary>
    /// Resolves a rule file. <paramref name="arg"/> may be a path to a .json file (anywhere), or the file name (with
    /// or without .json) or display name of a file in the instance's <c>Body Type Rules</c> folder. When
    /// <paramref name="arg"/> is null, the active file of <paramref name="bodyType"/> is used (the one the OBody Misc
    /// menu selects). Returns null with a reason when nothing, or more than one file, matches.
    /// </summary>
    public static BodyTypeRuleSet? Resolve(PatcherState state, string? arg, string? bodyType, out string error)
    {
        error = "";
        var ruleSets = state.BodyTypeRuleSets ?? new List<BodyTypeRuleSet>();
        if (arg == null)
        {
            if (string.IsNullOrWhiteSpace(bodyType))
            {
                error = "Pass --rule-file, or --body-type to use that body type's active rule file.";
                return null;
            }
            var active = SettingsIO_BodyTypeRules.ResolveActive(state.OBodySettings, ruleSets, bodyType);
            if (active == null)
            {
                error = "No rule file targets body type \"" + bodyType + "\". Body types with rule files: "
                    + string.Join(", ", SettingsIO_BodyTypeRules.BodyTypesWithFiles(ruleSets));
            }
            return active;
        }

        if (File.Exists(arg))
        {
            var full = Path.GetFullPath(arg);
            // A file of the instance's own folder is returned as loaded, so it is the same object the settings hold.
            var loaded = ruleSets.FirstOrDefault(r => string.Equals(r.FilePath, full, StringComparison.OrdinalIgnoreCase));
            if (loaded != null) return loaded;
            var errors = new List<string>();
            var ruleSet = SettingsIO_BodyTypeRules.LoadRuleSet(full, errors.Add, Console.Error.WriteLine);
            if (ruleSet == null) error = string.Join(" ", errors);
            return ruleSet;
        }

        string bare = arg.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? arg[..^5] : arg;
        var matches = ruleSets.Where(r =>
                string.Equals(Path.GetFileNameWithoutExtension(r.FileName), bare, StringComparison.OrdinalIgnoreCase)
                || string.Equals(r.Name, arg, StringComparison.OrdinalIgnoreCase))
            .Where(r => bodyType == null || string.Equals(r.BodyTypeName, bodyType, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (matches.Count == 1) return matches[0];
        error = matches.Count == 0
            ? "Rule file \"" + arg + "\" not found. Installed rule files: "
              + string.Join(", ", ruleSets.Select(r => r.FileName + " (" + r.Name + ", " + r.BodyTypeName + ")"))
            : "\"" + arg + "\" matches several rule files: " + string.Join(", ", matches.Select(r => r.FilePath))
              + ". Pass a path or add --body-type.";
        return null;
    }

    /// <summary>Installed presets by (label, gender), first wins -- the same lists the BodySlides menu shows.</summary>
    public static Func<string, Gender, BodySlideSetting?> PresetLookup(Settings_OBody settings)
    {
        var byKey = new Dictionary<(string, Gender), BodySlideSetting>();
        foreach (var p in settings?.BodySlidesFemale ?? new()) if (p != null) byKey.TryAdd((p.Label ?? "", Gender.Female), p);
        foreach (var p in settings?.BodySlidesMale ?? new()) if (p != null) byKey.TryAdd((p.Label ?? "", Gender.Male), p);
        return (label, gender) => byKey.TryGetValue((label, gender), out var preset) ? preset : null;
    }
}
