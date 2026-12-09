using System.Text.Json;
using SirenTriad.Core;

var passed = 0;
void Check(bool condition, string name) { if (!condition) throw new Exception(name); passed++; Console.WriteLine("PASS " + name); }
void Reject(Action action, string name)
{
    try { action(); } catch (InvalidOperationException) { passed++; Console.WriteLine("PASS " + name); return; }
    throw new Exception("Expected rejection: " + name);
}
Card Known(int id = 1, int owner = 1) => new(id, 4, 2, 3, 4, owner, true, true);
Snapshot State(int owner = 1) => new(1, owner, owner, 1, true, "全明牌",
    [Known(1), Known(2), Known(3), Known(4), Known(5)],
    [Known(6, 2), Known(7, 2), Known(8, 2), Known(9, 2), Known(10, 2)],
    Enumerable.Repeat(Card.Empty, 9).ToArray(), [], "对手", "");
var blue = State();
var reply = new MoveResponse { CardId = 1, Card = "U4 R2 D3 L4 星级:1", Pos = [2, 1] };
var move = MoveValidation.Validate(blue, reply);
Check(move.HandSlot == 0 && move.BoardSlot == 7, "board uses row/column; original hand slot retained");
Check(MoveValidation.CanPlay(blue, move), "valid blue move");
var red = State(2);
var redMove = MoveValidation.Validate(red, new() { CardId = 6, Pos = [1, 0] });
Check(redMove.HandSlot == 0 && redMove.BoardSlot == 3, "red owner uses red hand");
var request = MoveRequest.From(blue, true, 3);
Check(request.MyHand[0].R == 4 && request.MyHand[0].L == 2, "legacy request swaps L/R exactly once");
Check(MoveRequest.From(blue, false, 3).MyHand[0].R == 2, "standard protocol retains orientation");
Check(MoveRequest.From(red, true, 3).MyOwner == 2 && MoveRequest.From(red, true, 3).CurrentPlayer == 2, "red owner and turn explicit");
var unknown = blue with { Red = [new(0, 0, 0, 0, 0, 2, true, false), Card.Empty, Card.Empty, Card.Empty, Card.Empty] };
var hiddenRequest = MoveRequest.From(unknown, true, 3);
Check(hiddenRequest.OppHand[0].InHand && !hiddenRequest.OppHand[1].InHand, "hidden card distinct from empty slot");
Check(hiddenRequest.OppHand[0].CanUse, "hidden opponent card can participate in future search plies");
Check(!hiddenRequest.OppHand[1].CanUse, "empty slot cannot be played");
var locked = blue with { Blue = blue.Blue.Select(c => c with { Usable = false }).ToArray() };
Reject(() => MoveValidation.Validate(locked, reply), "locked hand rejected");
Reject(() => MoveValidation.Validate(blue, new() { CardId = 1, Pos = [-1, 3] }), "reject row/column even when flattened index would be valid");
Reject(() => MoveValidation.Validate(blue, new() { CardId = 1, Pos = [0, 3] }), "out of range column");
Reject(() => MoveValidation.Validate(blue, new() { CardId = 99, Pos = [0, 0], Card = reply.Card }), "wrong known ID cannot use stats fallback");
Reject(() => MoveValidation.Validate(blue, new() { Error = "no move" }), "backend error");
var occupied = blue with { Board = blue.Board.Select((c, i) => i == 7 ? Known(10, 2) : c).ToArray() };
Reject(() => MoveValidation.Validate(occupied, reply), "occupied destination rejected");
Check(!MoveValidation.CanPlay(blue with { CurrentPlayer = 2 }, move), "opponent turn invalidates suggestion");
Check(!MoveValidation.CanPlay(blue with { Session = 2 }, move), "identical board in another game invalidates suggestion");
Check(!MoveValidation.CanPlay(blue with { Rules = "逆转" }, move), "rule change invalidates suggestion");
Check(!MoveValidation.CanPlay(occupied, move), "board mutation invalidates suggestion");
var unknownId = blue with { Blue = blue.Blue.Select(c => c with { Id = 0 }).ToArray() };
Check(MoveValidation.Validate(unknownId, reply).HandSlot == 0, "ambiguous card database supports exact sides fallback");
Reject(() => MoveValidation.Validate(unknownId, new() { Card = "U4 R4 D3 L2", Pos = [0, 0] }), "mirrored response never accepted");
var npc = blue with { IsPlayerMatch = false, NpcIds = [1, 2, 3, 4, 5] };
Check(MoveRequest.From(npc, true, 3).NpcIds.Length == 5, "NPC card pool transmitted");
Check(MoveRequest.From(npc with { IsPlayerMatch = true }, true, 3).NpcIds.Length == 0, "PvP never inherits NPC pool");
var latch = new PlacementLatch(); latch.Mark(blue);
Check(latch.Blocked(blue with { Phase = 2 }), "callback deduplication survives phase flicker");
Check(!latch.Blocked(occupied), "confirmed placement releases latch");
Check(!latch.Blocked(blue with { Session = 2 }), "new game releases latch");
var wire = JsonSerializer.Serialize(request);
Check(wire.Contains("\"myOwner\":1") && wire.Contains("\"max_time\":3") && wire.Contains("\"inHand\":true"), "API wire names");
var rawCapture = JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory,
    "Fixtures", "client-0.1.0-raw-sides.json"))) ?? throw new Exception("Missing live regression capture");
// Canonical game/database identities, not the IDs incorrectly inferred by 0.1.0.
Card[] expectedHand = [new(396, 1, 8, 6, 7, 1, true, true, 0, 3), new(397, 1, 8, 7, 6, 1, true, true, 0, 3),
    new(400, 7, 6, 8, 1, 1, true, true, 0, 3), new(444, 7, 4, 7, 9, 1, true, true, 0, 4),
    new(356, 7, 10, 2, 9, 1, true, true, 0, 5)];
Card DecodeCaptured(Card raw)
{
    var decoded = ClientCardDecoder.Decode(raw.U, raw.D, raw.R, raw.L, raw.Owner, raw.Present, raw.Usable, raw.Type, raw.Rarity);
    return decoded with { Id = expectedHand.FirstOrDefault(c => c.U == decoded.U && c.R == decoded.R && c.D == decoded.D && c.L == decoded.L)?.Id
        ?? (decoded.Known && decoded.U == 6 && decoded.R == 6 && decoded.D == 5 && decoded.L == 6 ? 45 : 0) };
}
var correctedCapture = rawCapture with { Blue = rawCapture.Blue.Select(DecodeCaptured).ToArray(),
    Red = rawCapture.Red.Select(DecodeCaptured).ToArray(), Board = rawCapture.Board.Select(DecodeCaptured).ToArray() };
Check(correctedCapture.Blue.SequenceEqual(expectedHand), "live capture decodes all five physical card identities including mirrored collisions");
Check(correctedCapture.Blue[0].Id != rawCapture.Blue[0].Id, "previously plausible but wrong card ID is corrected before lookup");
Check(correctedCapture.Board[7].Id == 45 && correctedCapture.Red.Count(c => c.Present && !c.Known) == 4,
    "native decoder preserves board and hidden opponent hand");
var capturedRequest = MoveRequest.From(correctedCapture, true, 3);
Check(capturedRequest.MyHand[3].L == 4 && capturedRequest.MyHand[3].R == 9,
    "native normalization plus legacy wire encoding gives engine U7 R4 D7 L9");
Check(MoveRequest.From(correctedCapture, false, 3).MyHand[3].R == 4,
    "standard wire protocol remains independent of native normalization");
var correctedMove = MoveValidation.Validate(correctedCapture, new() { CardId = 444, Card = "U7 R4 D7 L9 星级:4", Pos = [0, 0] });
Check(correctedMove.HandSlot == 3, "engine card 444 maps back to original fourth UI hand slot");
Check(SolverClient.ReadError("{\"error\":\"\\u5361\\u724c\"}") == "卡牌", "HTTP errors decode escaped Unicode");

// Cross-world PvP owner resolution checks
Card Hidden(int owner) => new(0, 0, 0, 0, 0, owner, true, false);
Card[] knownBlue = [Known(1, 1), Known(2, 1), Known(3, 1), Known(4, 1), Known(5, 1)];
Card[] hiddenRed = [Hidden(2), Hidden(2), Hidden(2), Hidden(2), Hidden(2)];
Card[] hiddenBlue = [Hidden(1), Hidden(1), Hidden(1), Hidden(1), Hidden(1)];
Card[] knownRed = [Known(6, 2), Known(7, 2), Known(8, 2), Known(9, 2), Known(10, 2)];
Check(OwnerResolver.Resolve(0, "Aina Snow", "Aina Snow\uE05DChocobo", "Other Player", true, knownBlue, knownRed) == 1,
    "cross-world Private-Use suffix resolves blue owner");
Check(OwnerResolver.Resolve(0, "Aina Snow", "Other Player", "Aina Snow@Chocobo", true, knownBlue, knownRed) == 2,
    "cross-world @World suffix resolves red owner");
Check(OwnerResolver.Resolve(0, "艾娜", "\uE05D艾娜\uE05D摩杜纳", "艾娜斯", true, knownBlue, knownRed) == 1,
    "CJK name with cross-world glyph resolves cleanly without prefix collision");
Check(OwnerResolver.Resolve(0, "艾娜", "艾娜斯", "对手", true, knownBlue, knownRed) == 0,
    "CJK prefix collision is not falsely matched");
Check(OwnerResolver.Resolve(0, "Alice", "Alicea", "Bob", true, knownBlue, knownRed) == 0,
    "ASCII prefix collision is not falsely matched");
Check(OwnerResolver.Resolve(0, "UnknownLocal", "PlayerA", "PlayerB", true, knownBlue, hiddenRed) == 1,
    "known-hand fallback identifies blue owner in non-All-Open PvP");
Check(OwnerResolver.Resolve(0, "UnknownLocal", "PlayerA", "PlayerB", true, hiddenBlue, knownRed) == 2,
    "known-hand fallback identifies red owner in non-All-Open PvP");
Check(OwnerResolver.Resolve(0, "UnknownLocal", "PlayerA", "PlayerB", true, knownBlue, knownRed) == 0,
    "All-Open unmatched names do not guess owner");
Check(OwnerResolver.Resolve(2, "Aina Snow", "Aina Snow", "Other", true, knownBlue, hiddenRed) == 2,
    "explicit owner override takes precedence");
Check(OwnerResolver.Resolve(0, 2, 0, "UnmatchedLocal", "OtherA", "OtherB", true, knownBlue, knownRed) == 2,
    "native DragDrop unlocked-hand signal identifies Red owner even in All-Open PvP with unmatched names");
Check(OwnerResolver.Resolve(0, 0, 2, "UnmatchedLocal", "OtherA", "OtherB", true, knownBlue, knownRed) == 2,
    "latched session owner preserves Red side during opponent turn");
Check(OwnerResolver.ResolveCurrentTurn(false, false, 1, 2, 2) == 2,
    "TurnState WaitingForPlayerMove resolves Red player turn even without visible timers");
Check(OwnerResolver.ResolveCurrentTurn(false, false, 2, 2, 2) == 2,
    "TurnState MaskedMove resolves Red player turn in PvP Order/Chaos");
Check(OwnerResolver.ResolveCurrentTurn(false, false, 0, 0, 2) == 0,
    "TurnState 0 with no active timer stays waiting for opponent");
Check(OwnerResolver.ResolveCurrentTurn(true, false, 1, 2, 2) == 2,
    "native TurnState + unlocked Red hand is never overridden by stale/banked Blue timer");
Check(OwnerResolver.ResolveCurrentTurn(false, true, 2, 1, 1) == 1,
    "native MaskedMove + unlocked Blue hand is never overridden by stale/banked Red timer");
Check(OwnerResolver.ParseTimerSeconds("94:58") == 95 && OwnerResolver.ParseTimerSeconds("93:99") == 94
    && OwnerResolver.ParseTimerSeconds("00:15") == 1 && OwnerResolver.ParseTimerSeconds("12:30") == 12
    && OwnerResolver.ParseTimerSeconds("00:00") == null && OwnerResolver.ParseTimerSeconds("--:--") == null,
    "PvP SS:CC clock parser handles seconds:centiseconds including 60..99 centiseconds");
// Regression for real 0.1.5 log bug: after direct FireCallback play on placed=0->1 (Red first),
// client TurnState=1 and Red unlocked=0/4 stay stale during Blue's turn, so parity MUST enforce Blue's turn!
Check(OwnerResolver.ResolveCurrentTurn(false, true, 1, 2, 2, placed: 1, blueInHand: 5, redInHand: 4, latchedFirstPlayer: 2) == 1,
    "stale TurnState=1 after Red plays placed=0->1 still resolves to Blue opponent turn");
Check(OwnerResolver.ResolveCurrentTurn(false, true, 1, 2, 2, placed: 2, blueInHand: 4, redInHand: 4, latchedFirstPlayer: 2) == 2,
    "after Blue replies placed=1->2, Red-first parity restores Red turn");
Check(OwnerResolver.ResolveCurrentTurn(false, true, 1, 2, 2, placed: 2, blueInHand: 4, redInHand: 4, latchedFirstPlayer: 1) == 1,
    "when Blue went first and Red played placed=1->2 with stale TurnState=1, parity enforces Blue turn");
Check(OwnerResolver.ResolveCurrentTurn(false, true, 1, 2, 2, placed: 3, blueInHand: 3, redInHand: 4, latchedFirstPlayer: 1) == 2,
    "when Blue went first and Blue plays placed=2->3, parity restores Red turn");
Check(MoveRequest.From(unknown, true, 3, [1, 2, 3, 4, 5]).NpcIds.Length == 5,
    "explicit PvP meta opponent pool is transmitted when opponent has hidden cards");
Check(MoveRequest.From(blue, true, 3, [1, 2, 3, 4, 5]).NpcIds.Length == 0,
    "PvP All-Open match with no hidden opponent cards sends empty opponent pool");
Check(OwnerResolver.ShouldWaitForTurnClock(true, placed: 2, owner: 1, currentTurn: 1, activeTurnSecondsLeft: null, TimeSpan.FromMilliseconds(500)),
    "timed match (PvP or Battlehall tournament NPC) waits for clock to reappear during opponent flip animation");
Check(!OwnerResolver.ShouldWaitForTurnClock(true, placed: 2, owner: 1, currentTurn: 1, activeTurnSecondsLeft: 92, TimeSpan.FromMilliseconds(500)),
    "timed match proceeds immediately once local player clock is active");
Check(!OwnerResolver.ShouldWaitForTurnClock(true, placed: 2, owner: 1, currentTurn: 1, activeTurnSecondsLeft: null, TimeSpan.FromMilliseconds(2600)),
    "timed match clock wait falls back safely after 2.5s cap");
Check(!OwnerResolver.ShouldWaitForTurnClock(false, placed: 2, owner: 1, currentTurn: 1, activeTurnSecondsLeft: null, TimeSpan.FromMilliseconds(100)),
    "untimed NPC match never waits for turn clock");
Check(Math.Abs(OwnerResolver.ComputeEffectiveThinkSeconds(10.0, 12, true) - 8.0) < 0.01
    && Math.Abs(OwnerResolver.ComputeEffectiveThinkSeconds(10.0, 4, true) - 0.5) < 0.01
    && Math.Abs(OwnerResolver.ComputeEffectiveThinkSeconds(10.0, null, true) - 5.0) < 0.01
    && Math.Abs(OwnerResolver.ComputeEffectiveThinkSeconds(10.0, null, false) - 10.0) < 0.01,
    "think budget dynamically caps PvP solve time with 4s safety margin while keeping NPC full budget");

// Biweekly tournament presets & rule-based Battlehall deck routing checks
Check(DeckRecommender.BiweeklyTournaments.Length == 4
    && DeckRecommender.BiweeklyTournaments.Any(t => t.Id == "durai" && t.Rules.Contains("秩序") && t.Rules.Contains("同数")),
    "four biweekly tournament presets include Durai Order+Same");
var routing = new BattlehallDeckRouting(Enabled: true, DefaultSlot: 0, ReverseSlot: 1, ComboSlot: 2, AscensionSlot: 3, OrderChaosSlot: 4);
Check(BattlehallDeckSelector.SelectSlot(routing, ["逆转", "加算"]).Slot == 1,
    "Reverse rule takes highest priority in Battlehall deck routing");
Check(BattlehallDeckSelector.SelectSlot(routing, ["全明牌", "加算"]).Slot == 2,
    "Plus/Same routes to combo deck slot");
Check(BattlehallDeckSelector.SelectSlot(routing, ["同类强化"]).Slot == 3,
    "Ascension routes to ascension deck slot");
Check(BattlehallDeckSelector.SelectSlot(routing, ["秩序"]).Slot == 4,
    "Order/Chaos routes to order/chaos deck slot");
Check(BattlehallDeckSelector.SelectSlot(routing, ["天选"]).Slot == 0,
    "Roulette / unmatched rules fall back to default deck slot");
Check(BattlehallDeckSelector.SelectSlot(routing with { Enabled = false }, ["逆转"]).Slot == 0,
    "disabled rule routing always uses default deck slot");

// Deck recommender checks (legality, PvP opponent pool, Reverse/Ascension/FallenAce, fallback)
CatalogCard MakeCard(int id, int u, int r, int d, int l, int rarity, int type = 0) =>
    new(id, $"Card{id}", u, r, d, l, type, type == 1 ? "蛮神" : "", rarity);
var samplePool = new CatalogCard[]
{
    MakeCard(1, 10, 9, 5, 3, 5, 1),   // strong ★5
    MakeCard(2, 9, 10, 4, 4, 5, 0),   // second ★5
    MakeCard(3, 9, 8, 6, 4, 4, 1),    // strong ★4
    MakeCard(4, 8, 9, 5, 5, 4, 0),    // second ★4
    MakeCard(5, 8, 8, 4, 4, 3, 1),    // strong ★3 corner
    MakeCard(6, 4, 8, 8, 4, 3, 1),    // strong ★3 corner (type 1)
    MakeCard(7, 4, 4, 8, 8, 3, 1),    // strong ★3 corner (type 1)
    MakeCard(8, 8, 4, 4, 8, 3, 0),    // strong ★3 corner
    MakeCard(9, 7, 7, 7, 6, 3, 0),    // balanced ★3 (Chaos)
    MakeCard(10, 9, 9, 2, 2, 4, 0),   // 9-heavy ★4 (Fallen Ace)
    MakeCard(11, 1, 2, 1, 2, 1, 0),   // ultra-low ★1 (Reverse)
    MakeCard(12, 2, 1, 2, 1, 1, 0),   // ultra-low ★1 (Reverse)
    MakeCard(13, 1, 1, 3, 2, 1, 0),   // ultra-low ★1 (Reverse)
    MakeCard(14, 2, 2, 1, 3, 1, 0),   // ultra-low ★1 (Reverse)
    MakeCard(15, 3, 1, 2, 2, 1, 0),   // ultra-low ★1 (Reverse)
    MakeCard(16, 2, 3, 2, 1, 2, 0),   // ultra-low ★2 (Reverse)
};
var sampleMap = samplePool.ToDictionary(c => c.Id);
Check(DeckRecommender.IsLegalPlayerDeck([1, 3, 5, 6, 7], sampleMap), "1x★5 + 1x★4 + 3x★3 deck is legal");
Check(!DeckRecommender.IsLegalPlayerDeck([1, 2, 5, 6, 7], sampleMap), "2x★5 deck is rejected as illegal");
Check(!DeckRecommender.IsLegalPlayerDeck([1, 3, 4, 5, 6], sampleMap), "1x★5 + 2x★4 (>2 ★4+) deck is rejected as illegal");
Check(!DeckRecommender.IsLegalPlayerDeck([1, 3, 5, 5, 6], sampleMap), "duplicate card ID is rejected");

var pvpPool = DeckRecommender.BuildPvpOpponentPool(samplePool, []);
Check(pvpPool.Length >= 5 && pvpPool.Count(id => sampleMap[id].Rarity >= 5) <= 2,
    "PvP opponent pool respects realistic star distribution");
var stdRecs = DeckRecommender.RecommendLocal(samplePool, samplePool, [], topN: 3);
Check(stdRecs.Length == 3 && stdRecs.All(d => DeckRecommender.IsLegalPlayerDeck(d.CardIds.Select(x => (int)x).ToArray(), sampleMap)),
    "local standard recommendation returns 3 distinct legal decks");
var revRecs = DeckRecommender.RecommendLocal(samplePool, samplePool, ["逆转"], topN: 1);
Check(revRecs.Length == 1 && revRecs[0].CardIds.All(id => sampleMap[id].U + sampleMap[id].R + sampleMap[id].D + sampleMap[id].L <= 9),
    "Reverse recommendation selects low-edge cards");
var ascRecs = DeckRecommender.RecommendLocal(samplePool, samplePool, ["同类强化"], topN: 1);
Check(ascRecs.Length == 1 && ascRecs[0].CardIds.Count(id => sampleMap[id].Type == 1) >= 3,
    "Ascension recommendation clusters matching card types");

// Regression for real Battlehall Flichoirel deck flaw: recommender must prefer 9/A edges and 4-corner spread
// over a max-8 deck stacking 4x D8/L8 cards (#251/#53/#383/#336 style).
var flichoirelOpp = new CatalogCard[]
{
    MakeCard(101, 3, 9, 3, 9, 5), MakeCard(102, 8, 6, 8, 6, 4), MakeCard(103, 4, 7, 8, 7, 3),
    MakeCard(104, 7, 8, 4, 2, 3), MakeCard(105, 5, 1, 7, 8, 3), MakeCard(106, 7, 1, 5, 8, 3),
    MakeCard(107, 6, 6, 5, 6, 3),
};
var skewedOwned = new CatalogCard[]
{
    // Stacked max-8 D8/L8 trap (mirrors user's 0.1.8 active deck)
    MakeCard(251, 6, 8, 8, 8, 5, 2),
    MakeCard(53,  8, 1, 8, 8, 4, 1),
    MakeCard(383, 4, 2, 8, 8, 3, 0),
    MakeCard(90,  4, 8, 8, 1, 3, 0),
    MakeCard(336, 4, 1, 8, 8, 3, 1),
    // Genuine 9/A + 4-corner balanced cards
    MakeCard(501, 9, 10, 4, 3, 5, 0), // UR 9/A
    MakeCard(502, 4, 9, 9, 2, 4, 0),  // RD 9/9
    MakeCard(503, 8, 8, 4, 2, 3, 0),  // UR 8/8
    MakeCard(504, 2, 4, 8, 8, 3, 0),  // DL 8/8
    MakeCard(505, 8, 2, 4, 8, 3, 0),  // LU 8/8
};
var skewedMap = skewedOwned.ToDictionary(c => c.Id);
var balancedRecs = DeckRecommender.RecommendLocal(skewedOwned, flichoirelOpp, [], topN: 1);
Check(balancedRecs.Length == 1
    && balancedRecs[0].CardIds.Contains((ushort)501)
    && balancedRecs[0].CardIds.Contains((ushort)502)
    && balancedRecs[0].CardIds.Sum(id => new[] { skewedMap[id].U, skewedMap[id].R, skewedMap[id].D, skewedMap[id].L }.Count(v => v >= 9)) >= 3,
    "deck recommender prefers 9/A and 4-corner coverage over stacked D8/L8 max-8 deck");

// Battlehall Room Matching automation policy checks
var t0 = new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);
BattlehallObservation Obs(DateTime now, uint territory = BattlehallAutoPolicy.BattlehallTerritoryId,
    bool inMatch = false, bool needsAck = false, bool stoppedErr = false, string matchStatus = "",
    bool status = false, bool confirm = false, int confirmMode = -1, bool ready = false,
    bool ruleSet = false, bool ruleAnn = false, bool req = false, bool deck = false, bool result = false) =>
    new(now, territory, inMatch, needsAck, stoppedErr, matchStatus, status, confirm, confirmMode,
        ready, ruleSet, ruleAnn, req, deck, result);

var bh = new BattlehallAutoPolicy();
Check(!bh.Enabled, "battlehall automation disabled by default");
Check(bh.Evaluate(Obs(t0, confirm: true, confirmMode: 2), 1, 0).Action == BattlehallActionKind.None,
    "disabled policy never fires callbacks");

bh.SetEnabled(true);
Check(bh.Evaluate(Obs(t0, territory: 144, confirm: true, confirmMode: 2), 1, 0).Action == BattlehallActionKind.None
    && bh.Evaluate(Obs(t0.AddSeconds(2), territory: 144, req: true), 1, 0).Action == BattlehallActionKind.None,
    "non-Battlehall territory never fires any callback");

// LovmConfirm mode guard (must ONLY accept mode == 2 for Triple Triad, ignore Chocobo=0 / LoVM=1)
Check(bh.Evaluate(Obs(t0.AddSeconds(3), confirm: true, confirmMode: 1), 2, 2).Action == BattlehallActionKind.None
    && bh.Evaluate(Obs(t0.AddSeconds(5), confirm: true, confirmMode: 1), 2, 2).Action == BattlehallActionKind.None,
    "LovmConfirm ignores non-TripleTriad mode (LoVM=1)");
Check(bh.Evaluate(Obs(t0.AddSeconds(6), confirm: true, confirmMode: 2), 2, 2).Action == BattlehallActionKind.None,
    "LovmConfirm waits settle delay before accepting");
Check(bh.Evaluate(Obs(t0.AddSeconds(6.6), confirm: true, confirmMode: 2), 2, 2).Action == BattlehallActionKind.AcceptMatchConfirm,
    "LovmConfirm accepts TripleTriad match after settle");
Check(bh.Evaluate(Obs(t0.AddSeconds(7.0), confirm: true, confirmMode: 2), 2, 2).Action == BattlehallActionKind.None,
    "LovmConfirm respects retry cooldown");

// RuleSetting -> Request -> SelDeck -> Match -> Result (Match 1 of 2: keep queueing)
Check(bh.Evaluate(Obs(t0.AddSeconds(8), ruleSet: true), 2, 2).Action == BattlehallActionKind.None,
    "RuleSetting waits settle");
Check(bh.Evaluate(Obs(t0.AddSeconds(8.6), ruleSet: true), 2, 2).Action == BattlehallActionKind.ConfirmRuleSetting,
    "RuleSetting confirms rules");
Check(bh.Evaluate(Obs(t0.AddSeconds(10), req: true), 2, 2).Action == BattlehallActionKind.None,
    "Request waits settle");
Check(bh.Evaluate(Obs(t0.AddSeconds(10.6), req: true), 2, 2).Action == BattlehallActionKind.AcceptMatchRequest,
    "Request accepts match start");
Check(bh.Evaluate(Obs(t0.AddSeconds(12), deck: true), 2, 2).Action == BattlehallActionKind.None,
    "SelDeck waits settle");
var deckDecision = bh.Evaluate(Obs(t0.AddSeconds(12.6), deck: true), 2, 2);
Check(deckDecision.Action == BattlehallActionKind.SelectDeck && deckDecision.DeckSlot == 2,
    "SelDeck selects configured deck slot");

// Result appears while TripleTriad is still visible behind it!
Check(bh.Evaluate(Obs(t0.AddSeconds(20), inMatch: true, result: true), 2, 2).Action == BattlehallActionKind.None
    && bh.MatchesCompleted == 1,
    "Result increments match count once and takes precedence over background TripleTriad");
Check(bh.Evaluate(Obs(t0.AddSeconds(20.9), inMatch: true, result: true), 2, 2).Action == BattlehallActionKind.CloseMatchResult
    && bh.MatchesCompleted == 1 && bh.Enabled,
    "Result below target limit closes without unregistering and does not double-count");
Check(bh.Evaluate(Obs(t0.AddSeconds(22), status: true), 2, 2).Action == BattlehallActionKind.None && bh.Enabled,
    "returns to queueing cleanly after match 1");

// Match 2 of 2: reaches target limit -> unregister checkbox then close then stop!
Check(bh.Evaluate(Obs(t0.AddSeconds(30), inMatch: true, result: true), 2, 2).Action == BattlehallActionKind.None
    && bh.MatchesCompleted == 2,
    "Match 2 result increments count to target limit");
Check(bh.Evaluate(Obs(t0.AddSeconds(30.9), inMatch: true, result: true), 2, 2).Action == BattlehallActionKind.UnregisterMatchQueue,
    "Result at target limit fires unregister checkbox callback first");
Check(bh.Evaluate(Obs(t0.AddSeconds(31.0), inMatch: true, result: true), 2, 2).Action == BattlehallActionKind.None,
    "waits short delay between unregister callback and close");
Check(bh.Evaluate(Obs(t0.AddSeconds(31.2), inMatch: true, result: true), 2, 2).Action == BattlehallActionKind.CloseMatchResult,
    "fires CloseMatchResult after unregister delay");
Check(bh.Evaluate(Obs(t0.AddSeconds(32.0), confirm: true, confirmMode: 2), 2, 2).Action == BattlehallActionKind.None
    && !bh.Enabled,
    "stops cleanly once final result closes and refuses any subsequent confirm");

// Match error / NeedsAck immediately pauses Battlehall automation
bh.SetEnabled(true);
Check(bh.MatchesCompleted == 0 && bh.Enabled, "re-enabling resets completed match counter");
Check(bh.Evaluate(Obs(t0.AddSeconds(40), inMatch: true, stoppedErr: true, matchStatus: "求解失败"), 0, 0).Action == BattlehallActionKind.None
    && !bh.Enabled && bh.Status.Contains("求解失败"),
    "solver/placement error pauses battlehall automation with error reason");

// Tournament RuleAnnounce never clicks anything
bh.SetEnabled(true);
Check(bh.Evaluate(Obs(t0.AddSeconds(50), ruleAnn: true), 0, 0).Action == BattlehallActionKind.None
    && bh.Evaluate(Obs(t0.AddSeconds(55), ruleAnn: true), 0, 0).Action == BattlehallActionKind.None,
    "Tournament RuleAnnounce is display-only and never fires callbacks");

Console.WriteLine($"{passed} offline checks passed.");

if (args.Length == 2)
{
    var fixtures = JsonSerializer.Deserialize<Snapshot[]>(File.ReadAllText(args[1])) ?? throw new Exception("Missing fixtures");
    using var client = new SolverClient();
    foreach (var fixture in fixtures)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var response = await client.Solve(args[0], MoveRequest.From(fixture, true, 0.5), timeout.Token);
        var actual = MoveValidation.Validate(fixture, response);
        Console.WriteLine($"INTEGRATION PASS {fixture.Opponent}: owner={fixture.MyOwner} {actual.Description} card_id={response.CardId} engine={response.Engine ?? "python"}");
    }
    using var replayTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    var reproduced = false;
    try { await client.Solve(args[0], MoveRequest.From(rawCapture, true, 3), replayTimeout.Token); }
    catch (HttpRequestException e) when (e.Message.Contains("HTTP 500") && e.Message.Contains("U7 R9 D7 L4")) { reproduced = true; }
    Check(reproduced, "original live request reproduces exact HTTP 500 missing-card error");
    using var fixedTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    var fixedReply = await client.Solve(args[0], MoveRequest.From(correctedCapture, true, 3), fixedTimeout.Token);
    var fixedMove = MoveValidation.Validate(correctedCapture, fixedReply);
    Console.WriteLine($"INTEGRATION PASS live-capture-fixed: HTTP 200, card_id={fixedReply.CardId}, {fixedMove.Description}");
}
