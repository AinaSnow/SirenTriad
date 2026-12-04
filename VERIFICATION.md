# Verification — 2026-10-14

Build: Release, .NET SDK 10.0.401, installed Hooks/dev runtime, Dalamud API 15. DLL and manifest assembly versions are both `0.1.1.0`.

## Completed

- 34 offline checks passed in `Tests/Program.cs`: the original 27 checks plus seven regressions for native physical-side decoding, plausible but wrong mirrored card IDs, hidden/board preservation, independent wire protocols, correct UI hand-slot matching, and readable Unicode errors.
- 9 real HTTP integration cases passed using the user's **existing** `TTC_Siren.exe`, SHA-256 `E8368FED1D95AB145FF01A1BC3F19B20B995BE3DADF858DEDF6200793A7EBDDA`:

| Case | Our owner | Outcome |
| --- | --- | --- |
| NPC, no extra rules, hidden opponent hand | Blue | Legal card and position |
| Player, all open | Blue | Legal card and position |
| Player, all open | Red | Legal card and position |
| NPC, Same + Plus | Blue | Legal card and position |
| Player, Reverse + Fallen Ace | Red | Legal card and position |
| NPC, Order | Blue | Legal card and position |
| NPC midgame with multiple cards/cells and hidden opponent hand | Blue | Legal card and position |
| Player midgame with multiple cards/cells | Red | Legal card and position |
| NPC midgame, Chaos, only middle hand slot available | Blue | Selected middle slot (card 7) |

The first six cases have one vacant board cell. The last three exercise actual choice among multiple cells/cards. The tests establish protocol compatibility and legal response mapping, not strategic optimality or game-client behavior.

- Real user diagnostic replay: the original 0.1.0 request reproduced HTTP 500 with `Hand card not found in database: U7 R9 D7 L4`. After decoding native sides correctly, the same captured match returned HTTP 200, card ID 356, hand slot 5, position `[2,0]`. Thus 10 successful live engine requests plus one expected HTTP 500 reproduction passed. The capture is anonymized in `Tests/Fixtures/client-0.1.0-raw-sides.json`.

Output: local ignored `diagnostics/engine-tests.log`. The test process listened only on loopback port 15001 and was stopped afterwards.

## Still requires the game

The user's real-game diagnostic was inspected and replayed; no live game session was controlled. That capture verifies the observed side-layout issue. UI masks, broader rule-node traversal, player name/timer identification, callback success, animation timing, new-match detection and the complete variety of special rules still need live-client testing. First use should compare the displayed state and execute one suggested card before enabling automatic play.

Original TriadTournament DLL, user engine files, user plugin configuration and remote repositories were not modified. No release or subscription index was published.
