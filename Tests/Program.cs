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
