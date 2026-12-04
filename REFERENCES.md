# Sources

- TTC Siren: https://github.com/extrant/TTC_Siren/tree/ec6136949aeb6ba2e5c3759a80ea02a9f50c29ae
  - `docs/API.md`, `Python/ai_server.py`, `CSharp/src/` inspected for the HTTP contract and solver architecture.
  - No LICENSE file found in the inspected checkout. Solver code and card CSV are not copied into this plugin or its package; it connects to the user's separately supplied service.
- User's local `TriadTournament.dll` 0.1.0.0 at `C:\Users\AinaSnow\AppData\Roaming\XIVLauncher\dev\Triad`: inspected read-only for UI field layouts, mode gates and callback arguments. Decompiled source and original binary are not shipped in this project.
- User's `C:\Users\AinaSnow\Downloads\engine\TTC_Siren.exe`:
  - SHA-256: `E8368FED1D95AB145FF01A1BC3F19B20B995BE3DADF858DEDF6200793A7EBDDA`.
  - Its adjacent `TTC_Siren_PYPY/ai_server.py` confirms legacy side parsing; the EXE was also tested directly via HTTP.
- FFXIVClientStructs local checkout: `AddonTripleTriad`, `AtkUnitBase`, `AtkValue`; compiled references are the installed Hooks/dev assemblies.
- Saucy, BSD-3-Clause: https://github.com/PunishXIV/Saucy/tree/6f36d37335479dc59d3fc602bc576c000df0b157
  - `UIReaderTriadGame`, `TriadTurnState`, `TriadBoardAutomation` used to corroborate node traversal, turn field 23, card masks, and callback 14. Attribution and license are included in THIRD-PARTY-NOTICES.txt.

Reference checkouts, downloaded tools, game copies and engine binaries are not plugin source or release contents.
