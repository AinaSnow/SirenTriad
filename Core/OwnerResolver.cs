namespace SirenTriad.Core;

public static class OwnerResolver
{
    public static int Resolve(int ownerOverride, string localName, string blueName, string redName,
        bool isPlayerMatch, Card[] blue, Card[] red)
    {
        if (ownerOverride is 1 or 2) return ownerOverride;

        var local = TrimName(localName);
        var blueTrim = TrimName(blueName);
        var redTrim = TrimName(redName);

        if (local.Length > 0)
        {
            var blueExact = string.Equals(blueTrim, local, StringComparison.Ordinal);
            var redExact = string.Equals(redTrim, local, StringComparison.Ordinal);
            if (blueExact != redExact) return blueExact ? 1 : 2;

            // Cross-world Battlehall PvP names can include world or icon suffixes after the character name.
            var bluePrefix = StartsWithPlayerName(blueTrim, local);
            var redPrefix = StartsWithPlayerName(redTrim, local);
            if (bluePrefix != redPrefix) return bluePrefix ? 1 : 2;
        }

        if (!isPlayerMatch) return 1;

        // In non-All-Open PvP, only the local player's hand is fully known while hidden cards exist on the opponent side.
        var bluePresent = blue.Where(c => c.Present).ToArray();
        var redPresent = red.Where(c => c.Present).ToArray();
        if (bluePresent.Length > 0 && redPresent.Length > 0)
        {
            var blueAllKnown = bluePresent.All(c => c.Known);
            var redAllKnown = redPresent.All(c => c.Known);
            if (blueAllKnown != redAllKnown) return blueAllKnown ? 1 : 2;
        }

        return 0;
    }

    private static string TrimName(string value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var start = 0;
        var end = value.Length;
        while (start < end && IsTrimChar(value[start])) start++;
        while (end > start && IsTrimChar(value[end - 1])) end--;
        return value[start..end];
    }

    private static bool IsTrimChar(char ch) => char.IsWhiteSpace(ch) || ch is >= '\uE000' and <= '\uF8FF';

    private static bool StartsWithPlayerName(string displayName, string localName)
    {
        if (displayName.Length <= localName.Length
            || !displayName.StartsWith(localName, StringComparison.Ordinal))
            return false;
        // Require a non-letter/digit boundary (e.g. FFXIV cross-world Private-Use glyph, '@', space)
        // so "Alice" does not match "Alicea" and CJK "艾娜" does not match "艾娜斯".
        return !char.IsLetterOrDigit(displayName[localName.Length]);
    }
}
