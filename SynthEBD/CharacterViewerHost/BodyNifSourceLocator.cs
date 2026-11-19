using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;

namespace SynthEBD;

/// <summary>Which mod supplies the body mesh a viewer has loaded.</summary>
/// <param name="Text">One-line readout: the mod's name, or <see cref="BodyNifSourceLocator.UnknownLabel"/>.</param>
/// <param name="Detail">The files compared and every mod holding an identical copy, or why the source is unknown.</param>
public sealed record BodyNifSourceInfo(string Text, string Detail);

/// <summary>
/// Finds the mod a loaded body NIF comes from: every mod holding a file at the same Data-relative path is compared
/// byte for byte with the file the game Data folder serves. Comparing content rather than trusting the path alone
/// identifies the conflict winner without reading the mod manager's load order.
/// </summary>
public sealed class BodyNifSourceLocator
{
    /// <summary>Name shown for a file in Mod Organizer 2's overwrite folder, where BodySlide output often lands.</summary>
    public const string OverwriteLabel = "Overwrite";

    /// <summary>Shown whenever the source can't be determined.</summary>
    public const string UnknownLabel = "Unknown";

    /// <summary>Tooltip for a viewer with no body mesh loaded.</summary>
    public const string NoBodyLoadedDetail = "No body mesh is loaded.";

    private readonly VM_SettingsModManager _modManager;
    private readonly IEnvironmentStateProvider _environment;
    private readonly Logger _logger;
    private readonly object _gate = new();
    private readonly Dictionary<string, Task<BodyNifSourceInfo>> _results = new(StringComparer.OrdinalIgnoreCase);

    public BodyNifSourceLocator(VM_SettingsModManager modManager, IEnvironmentStateProvider environment, Logger logger)
    {
        _modManager = modManager;
        _environment = environment;
        _logger = logger;
    }

    /// <summary>Looks up <paramref name="nifPath"/> off the UI thread. Results are reused until the served file or
    /// the mods folder changes, since viewers reload the same body often.</summary>
    public Task<BodyNifSourceInfo> LocateAsync(string? nifPath)
    {
        string? modsRoot = _modManager.ModManagerType switch
        {
            ModManager.ModOrganizer2 => _modManager.MO2IntegrationVM.ModFolderPath,
            ModManager.Vortex => _modManager.VortexIntegrationVM.StagingFolderPath,
            _ => null,
        };
        string dataFolder = _environment.DataFolderPath;
        if (string.IsNullOrWhiteSpace(nifPath) || !File.Exists(nifPath))
        {
            return Task.FromResult(Unknown(NoBodyLoadedDetail));
        }

        string? overwrite = _modManager.ModManagerType == ModManager.ModOrganizer2 && !string.IsNullOrWhiteSpace(modsRoot)
            ? GetMo2OverwriteFolder(modsRoot)
            : null;
        var served = new FileInfo(nifPath);
        string key = string.Join("|", modsRoot, nifPath, served.Length, served.LastWriteTimeUtc.Ticks);
        lock (_gate)
        {
            if (!_results.TryGetValue(key, out var result))
            {
                result = Task.Run(() => LocateOrLog(nifPath, dataFolder, modsRoot, overwrite));
                _results[key] = result;
            }
            return result;
        }
    }

    private BodyNifSourceInfo LocateOrLog(string nifPath, string dataFolder, string? modsRoot, string? overwrite)
    {
        try
        {
            return Locate(nifPath, dataFolder, modsRoot, overwrite);
        }
        catch (Exception ex)
        {
            _logger.LogMessage("Could not determine which mod provides '" + nifPath + "': " + ex.Message);
            return Unknown("The mods folder could not be read: " + ex.Message);
        }
    }

    private static BodyNifSourceInfo Unknown(string reason) => new(UnknownLabel, reason);

    /// <summary>The overwrite folder beside a Mod Organizer 2 mods folder, or null when there is none.</summary>
    public static string? GetMo2OverwriteFolder(string modsRoot)
    {
        var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(modsRoot));
        if (string.IsNullOrEmpty(parent)) return null;
        var overwrite = Path.Combine(parent, "overwrite");
        return Directory.Exists(overwrite) ? overwrite : null;
    }

    /// <summary>Compares the loaded body, and its other weight variant when it has one, against the mods folder.
    /// Anything that prevents an answer is reported as <see cref="UnknownLabel"/> with the reason in the detail.</summary>
    public static BodyNifSourceInfo Locate(string? nifPath, string? dataFolder, string? modsRoot, string? overwriteFolder)
    {
        if (string.IsNullOrWhiteSpace(nifPath)) return Unknown(NoBodyLoadedDetail);
        if (string.IsNullOrWhiteSpace(modsRoot) || !Directory.Exists(modsRoot))
        {
            return Unknown("The mods folder set in Mod Manager Integration was not found: "
                + (string.IsNullOrWhiteSpace(modsRoot) ? "(none set)" : modsRoot));
        }
        if (string.IsNullOrWhiteSpace(dataFolder) || GetDataRelativePath(nifPath, dataFolder) == null)
        {
            return Unknown("This body mesh is not a loose file in the game data folder: " + nifPath);
        }

        var variants = GetWeightVariants(nifPath)
            .Select(path => (Path: GetDataRelativePath(path, dataFolder)!,
                             Mods: FindProvidingMods(GetDataRelativePath(path, dataFolder)!, path, modsRoot, overwriteFolder)))
            .ToList();
        if (variants.Count == 0) return Unknown("The body mesh file was not found: " + nifPath);

        bool sameEverywhere = variants.All(v => v.Mods.SequenceEqual(variants[0].Mods, StringComparer.OrdinalIgnoreCase));
        string text = sameEverywhere
            ? Summarize(variants[0].Mods)
            : string.Join(", ", variants.Select(v => Summarize(v.Mods) + " (" + Path.GetFileNameWithoutExtension(v.Path) + ")"));
        string detail = string.Join(Environment.NewLine + Environment.NewLine, variants.Select(v =>
            v.Path + Environment.NewLine + (v.Mods.Count > 0
                ? "Identical copy in: " + string.Join(", ", v.Mods)
                : "No mod in " + modsRoot + " has an identical copy of this file.")));
        return new BodyNifSourceInfo(text, detail);
    }

    private static string Summarize(IReadOnlyList<string> mods) => mods.Count switch
    {
        0 => UnknownLabel,
        1 => mods[0],
        _ => mods[0] + " (+" + (mods.Count - 1) + " identical)",
    };

    /// <summary><paramref name="filePath"/> relative to <paramref name="dataFolder"/>, or null when it lies outside
    /// it (a mesh extracted from an archive to a temporary folder, for example).</summary>
    public static string? GetDataRelativePath(string filePath, string dataFolder)
    {
        var relative = Path.GetRelativePath(Path.GetFullPath(dataFolder), Path.GetFullPath(filePath));
        bool outside = Path.IsPathRooted(relative) || relative == ".."
            || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        return outside ? null : relative;
    }

    /// <summary>Both existing files of a <c>_0</c> / <c>_1</c> body pair, since either can come from a different
    /// mod and scans read both. Any other name is just itself.</summary>
    public static List<string> GetWeightVariants(string nifPath)
    {
        var stem = Path.GetFileNameWithoutExtension(nifPath);
        if (!stem.EndsWith("_0", StringComparison.Ordinal) && !stem.EndsWith("_1", StringComparison.Ordinal))
        {
            return File.Exists(nifPath) ? new List<string> { nifPath } : new List<string>();
        }
        var dir = Path.GetDirectoryName(nifPath) ?? "";
        var prefix = stem[..^1];
        return new[] { "0", "1" }
            .Select(suffix => Path.Combine(dir, prefix + suffix + Path.GetExtension(nifPath)))
            .Where(File.Exists)
            .ToList();
    }

    /// <summary>Names of the mods holding an identical copy of <paramref name="servedFile"/> at
    /// <paramref name="relativePath"/>: the overwrite folder first, then mods alphabetically.</summary>
    public static List<string> FindProvidingMods(string relativePath, string servedFile, string modsRoot, string? overwriteFolder)
    {
        long length = new FileInfo(servedFile).Length;
        byte[]? servedHash = null;
        bool IsIdentical(string candidate)
        {
            if (!File.Exists(candidate) || new FileInfo(candidate).Length != length) return false;
            servedHash ??= HashFile(servedFile);
            return HashFile(candidate).AsSpan().SequenceEqual(servedHash);
        }

        var mods = new List<string>();
        if (!string.IsNullOrEmpty(overwriteFolder) && IsIdentical(Path.Combine(overwriteFolder, relativePath)))
        {
            mods.Add(OverwriteLabel);
        }
        foreach (var modFolder in Directory.EnumerateDirectories(modsRoot).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
        {
            if (IsIdentical(Path.Combine(modFolder, relativePath))) mods.Add(Path.GetFileName(modFolder));
        }
        return mods;
    }

    private static byte[] HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return SHA256.HashData(stream);
    }
}
