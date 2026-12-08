using System.Text.RegularExpressions;

namespace SirenTriad.Core;

public static class OwnerResolver
{
    private static readonly Regex ClockPattern = new(@"^\s*(?:(?<m>\d{1,2}):(?<s>\d{2})|(?<sec>\d{1,3}))\s*$", RegexOptions.Compiled);

    public static int Resolve(int ownerOverride, string localName, string blueName, string redName,
        bool isPlayerMatch, Card[] blue, Card[] red) =>
        Resolve(ownerOverride, 0, 0, localName, blueName, redName, isPlayerMatch, blue, red);

    public static int Resolve(
        int ownerOverride,
        int unlockedHandOwner,
        int latchedSessionOwner,
        string localName,
        string blueName,
        string redName,
        bool isPlayerMatch,
        Card[] blue,
        Card[] red)
    {
        if (ownerOverride is 1 or 2) return ownerOverride;

        // Authoritative native signal: during NormalMove / MaskedMove, FFXIV clears
        // DragDropFlag.Locked exclusively on the local player's playable hand.
        if (unlockedHandOwner is 1 or 2) return unlockedHandOwner;
        if (latchedSessionOwner is 1 or 2) return latchedSessionOwner;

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

    public static int ResolveCurrentTurn(
        bool blueTimer,
        bool redTimer,
        byte turnState,
        int unlockedHandOwner,
        int resolvedOwner)
    {
        // Authoritative native signal FIRST: TurnState 1 (NormalMove) and 2 (MaskedMove) only occur
        // on the local player's turn. Never let a stale or banked opponent clock override our own turn!
        if (turnState is 1 or 2)
        {
            if (unlockedHandOwner is 1 or 2) return unlockedHandOwner;
            if (resolvedOwner is 1 or 2) return resolvedOwner;
        }
        if (blueTimer != redTimer) return blueTimer ? 1 : 2;
        return 0;
    }

    public static int? ParseTimerSeconds(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var m = ClockPattern.Match(text);
        if (!m.Success) return null;
        int total;
        if (m.Groups["sec"].Success)
        {
            total = int.Parse(m.Groups["sec"].Value);
        }
        else
        {
            var mins = int.Parse(m.Groups["m"].Value);
            var secs = int.Parse(m.Groups["s"].Value);
            if (secs >= 60) return null;
            total = mins * 60 + secs;
        }
        return total > 0 ? total : null;
    }

    public static double ComputeEffectiveThinkSeconds(double configuredSeconds, int? turnSecondsLeft, bool isPlayerMatch)
    {
        var budget = Math.Clamp(configuredSeconds, 0.5, 10.0);
        if (turnSecondsLeft is > 0)
        {
            // Keep at least 4.0s headroom for engine round-trip, placement callback, and server confirmation.
            var safeMax = Math.Max(0.5, turnSecondsLeft.Value - 4.0);
            return Math.Min(budget, safeMax);
        }
        // In PvP without a readable clock, cap at 5.0s so we stay safely inside a 15s turn timer.
        return isPlayerMatch ? Math.Min(budget, 5.0) : budget;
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
