using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace SirenTriad.Core;

public sealed record Card(int Id, int U, int R, int D, int L, int Owner, bool Present, bool Usable, int Type = 0, int Rarity = 0)
{
    public bool Known => U is >= 1 and <= 10 && R is >= 1 and <= 10 && D is >= 1 and <= 10 && L is >= 1 and <= 10;
    public static Card Empty => new(0, 0, 0, 0, 0, 0, false, false);
}

public sealed record Snapshot(long Session, int MyOwner, int CurrentPlayer, byte Phase, bool IsPlayerMatch,
    string Rules, Card[] Blue, Card[] Red, Card[] Board, int[] NpcIds, string Opponent, string Problem)
{
    [JsonIgnore] public Card[] MyHand => MyOwner == 2 ? Red : Blue;
    [JsonIgnore] public Card[] OppHand => MyOwner == 2 ? Blue : Red;
    [JsonIgnore] public int Placed => Board.Count(c => c.Present);
    [JsonIgnore] public bool CanSolve => Problem.Length == 0 && MyOwner is 1 or 2 && CurrentPlayer == MyOwner && Phase is 1 or 2
        && Placed < 9 && MyHand.Any(c => c.Present && c.Usable && c.Known);
    // Full value identity, including ownership flips, rules, hand masks and match generation.
    [JsonIgnore] public string Key => JsonSerializer.Serialize(this);
}

public sealed record WireCard(
    [property: JsonPropertyName("numU")] int U,
    [property: JsonPropertyName("numR")] int R,
    [property: JsonPropertyName("numD")] int D,
    [property: JsonPropertyName("numL")] int L,
    [property: JsonPropertyName("canUse")] bool CanUse,
    [property: JsonPropertyName("inHand")] bool InHand,
    [property: JsonPropertyName("owner")] int Owner,
    [property: JsonPropertyName("pos"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int[]? Pos = null);

public sealed record MoveRequest(
    [property: JsonPropertyName("board")] WireCard[] Board,
    [property: JsonPropertyName("myHand")] WireCard[] MyHand,
    [property: JsonPropertyName("oppHand")] WireCard[] OppHand,
    [property: JsonPropertyName("myOwner")] int MyOwner,
    [property: JsonPropertyName("currentPlayer")] int CurrentPlayer,
    [property: JsonPropertyName("rules")] string Rules,
    [property: JsonPropertyName("npcIds")] int[] NpcIds,
    [property: JsonPropertyName("max_time")] double MaxTime,
    [property: JsonPropertyName("max_depth")] int MaxDepth = 10,
    [property: JsonPropertyName("solver")] string Solver = "minimax")
{
    public static MoveRequest From(Snapshot s, bool legacySides, double seconds, int[]? pvpOpponentPool = null)
    {
        WireCard Convert(Card c, int[]? pos = null) => new(c.U, legacySides ? c.L : c.R, c.D,
            legacySides ? c.R : c.L, c.Present && c.Usable, c.Present, c.Owner, pos);
        var oppPool = !s.IsPlayerMatch
            ? s.NpcIds
            : (pvpOpponentPool is { Length: >= 5 } && s.OppHand.Any(c => c.Present && !c.Known) ? pvpOpponentPool : []);
        return new(s.Board.Select((c, i) => (c, i)).Where(x => x.c.Present)
            .Select(x => Convert(x.c, [x.i / 3, x.i % 3])).ToArray(),
            s.MyHand.Select(c => Convert(c)).ToArray(), s.OppHand.Select(c => Convert(c) with { CanUse = c.Present }).ToArray(),
            s.MyOwner, s.CurrentPlayer, s.Rules, oppPool, Math.Clamp(seconds, 0.5, 10));
    }
}

public sealed class MoveResponse
{
    [JsonPropertyName("card_id")] public int CardId { get; set; }
    [JsonPropertyName("card")] public string? Card { get; set; }
    [JsonPropertyName("pos")] public int[]? Pos { get; set; }
    [JsonPropertyName("error")] public string? Error { get; set; }
    [JsonPropertyName("engine")] public string? Engine { get; set; }
}

public sealed record Suggestion(string Key, int HandSlot, int BoardSlot, string Description);

public static class MoveValidation
{
    public static Suggestion Validate(Snapshot snapshot, MoveResponse reply)
    {
        if (!snapshot.CanSolve) throw new InvalidOperationException("当前不是可行动的我方回合。");
        if (!string.IsNullOrEmpty(reply.Error)) throw new InvalidOperationException(reply.Error);
        if (reply.Pos is not { Length: 2 } pos || pos.Any(v => v < 0 || v > 2))
            throw new InvalidOperationException("求解器没有返回有效的行列坐标。");
        var target = pos[0] * 3 + pos[1];
        if (snapshot.Board[target].Present) throw new InvalidOperationException("目标格已被占用。");
        var sides = Regex.Match(reply.Card ?? "", @"U(?<u>\d+)\s+R(?<r>\d+)\s+D(?<d>\d+)\s+L(?<l>\d+)");
        // Card IDs are authoritative when known. Never match a mirrored card as an error fallback.
        for (var i = 0; i < snapshot.MyHand.Length; i++)
        {
            var c = snapshot.MyHand[i];
            if (!c.Present || !c.Usable || !c.Known) continue;
            var idMatches = c.Id > 0 && c.Id == reply.CardId;
            var statsMatch = sides.Success && c.U == int.Parse(sides.Groups["u"].Value)
                && c.R == int.Parse(sides.Groups["r"].Value) && c.D == int.Parse(sides.Groups["d"].Value)
                && c.L == int.Parse(sides.Groups["l"].Value);
            if (idMatches || (c.Id == 0 && statsMatch))
                return new(snapshot.Key, i, target, $"手牌 {i + 1} → 第 {pos[0] + 1} 行，第 {pos[1] + 1} 列");
        }
        throw new InvalidOperationException("返回卡牌不在当前可用手牌中；检查引擎版本与左右协议设置。");
    }

    public static bool CanPlay(Snapshot current, Suggestion move) => current.CanSolve && current.Key == move.Key
        && move.HandSlot is >= 0 and < 5 && move.BoardSlot is >= 0 and < 9
        && current.MyHand[move.HandSlot].Present && current.MyHand[move.HandSlot].Usable && !current.Board[move.BoardSlot].Present;
}

public sealed class PlacementLatch
{
    private long session = -1;
    private int placed = -1;
    public bool Blocked(Snapshot s) => session == s.Session && s.Placed <= placed;
    public void Mark(Snapshot s) { session = s.Session; placed = s.Placed; }
    public void Reset() { session = -1; placed = -1; }
}
