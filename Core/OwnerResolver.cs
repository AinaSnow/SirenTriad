using System.Text.RegularExpressions;

namespace SirenTriad.Core;

public static class OwnerResolver
{
    private static readonly Regex ClockPattern = new(@"^\s*(?:(?<s>\d{1,3}):(?<c>\d{2})|(?<sec>\d{1,3}))\s*$", RegexOptions.Compiled);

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

    /// <summary>
    /// Determines whose turn it is. Once the first card has been placed (placed > 0), turns in Triple Triad
    /// strictly alternate from the first mover, so (firstPlayer, placed) is exact even when calling FireCallback
    /// directly leaves client-side TurnState/DragDropFlag stale during the opponent's turn.
    /// </summary>
    public static int ResolveCurrentTurn(
        bool blueTimer,
        bool redTimer,
        byte turnState,
        int unlockedHandOwner,
        int resolvedOwner,
        int placed = 0,
        int blueInHand = 5,
        int redInHand = 5,
        int latchedFirstPlayer = 0)
    {
        if (placed > 0)
        {
            var firstPlayer = latchedFirstPlayer is 1 or 2
                ? latchedFirstPlayer
                : (blueInHand != redInHand && blueInHand + redInHand + placed == 10
                    ? (blueInHand < redInHand ? 1 : 2)
                    : 0);
            if (firstPlayer is 1 or 2)
                return placed % 2 == 0 ? firstPlayer : (firstPlayer == 1 ? 2 : 1);
        }

        // On placed == 0 (or before first-mover parity is known), TurnState 1/2 is clean and authoritative.
        if (turnState is 1 or 2)
        {
            if (unlockedHandOwner is 1 or 2) return unlockedHandOwner;
            if (resolvedOwner is 1 or 2) return resolvedOwner;
        }
        if (blueTimer != redTimer) return blueTimer ? 1 : 2;
        return 0;
    }

    /// <summary>
    /// Parses FFXIV Triple Triad PvP clock text, which uses "SS:CC" (seconds:centiseconds, e.g. "94:58" = 94.58s).
    /// Returns null for "00:00" or non-clock strings.
    /// </summary>
    public static int? ParseTimerSeconds(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var m = ClockPattern.Match(text);
        if (!m.Success) return null;
        if (m.Groups["sec"].Success)
        {
            var bare = int.Parse(m.Groups["sec"].Value);
            return bare > 0 ? bare : null;
        }

        var secs = int.Parse(m.Groups["s"].Value);
        var centis = int.Parse(m.Groups["c"].Value);
        if (secs == 0 && centis == 0) return null;
        return Math.Max(1, secs + (centis >= 50 ? 1 : 0));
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

    /// <summary>
    /// After an opponent plays a card in any timed match (Battlehall PvP or Tournament NPC, placed > 0),
    /// FFXIV keeps the local player's clock hidden while capture/flip/Chaos animations run (typically 0.6~2.2s),
    /// and unhides it only once board owners and hand locks are final.
    /// Waiting for clock > 0 (capped at 2.5s fallback) prevents solving &amp; playing on stale pre-flip states.
    /// </summary>
    public static bool ShouldWaitForTurnClock(
        bool sessionHasClock,
        int placed,
        int owner,
        int currentTurn,
        int? activeTurnSecondsLeft,
        TimeSpan waitElapsed) =>
        sessionHasClock
        && placed > 0
        && owner is 1 or 2
        && currentTurn == owner
        && activeTurnSecondsLeft is not > 0
        && waitElapsed < TimeSpan.FromMilliseconds(2500);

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
