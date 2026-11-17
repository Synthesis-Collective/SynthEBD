namespace SynthEBD;

/// <summary>
/// Parses the "{preset}@{weight}" form the preset lists' Copy with weight context menu puts on
/// the clipboard (e.g. "ClaudeTest_03_Band_HiVol2@25"), so pasting it into a preset filter can
/// jump straight to that slice. The split is on the LAST '@', so a preset name containing '@'
/// still parses as long as the text after it is a weight.
/// </summary>
public static class PresetWeightToken
{
    /// <summary>True when <paramref name="text"/> ends in "@{integer 0-100}" with a non-empty name
    /// before it. Surrounding whitespace on either part is ignored.</summary>
    public static bool TryParse(string? text, out string presetName, out int weight)
    {
        presetName = "";
        weight = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;

        int at = text.LastIndexOf('@');
        if (at <= 0 || at == text.Length - 1) return false;

        string name = text.Substring(0, at).Trim();
        string weightText = text.Substring(at + 1).Trim();
        if (name.Length == 0) return false;
        if (!int.TryParse(weightText, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out int parsed)) return false;
        if (parsed < 0 || parsed > 100) return false;

        presetName = name;
        weight = parsed;
        return true;
    }
}
