# Progress

## Current state

Phase 1 core exists as C# / .NET 10 (LTS) code and passes 253 unit tests on the ARM64 dev laptop. The full pipeline runs offline: `--provider fixture --no-sim` fetches NOTAMs, classifies them, plans objects, "spawns" them to a log and serves the viewer. **First sim run done 2026-11-29** (x64 PC, MSFS 2024, parked at EGLL, `--provider notac --airports EGLL`): SimConnect connects, facility data for EGLL decodes (runways included), NOTAC returned 33 NOTAMs (9,994 credits left) and the app planned spawns. **No object appeared**: the sim rejected every spawn (see Next). The airport list failed to decode, so without `--airports` no airport was found; a fix is written but not yet run on the sim. The Notamify provider has never talked to the real service (no key). NOTAC syncs through its delta feed into a SQLite mirror, so after the first load it fetches only changes.

## Done

- 2026-11-17: Research and planning docs written (commits 51ff5c9, 701b122).
- 2026-11-23: Orchestrator setup: CLAUDE.md, `builder` and `reviewer` agents, `reflect` skill, progress / decisions / known-issues docs.
- 2026-11-24: Phase 0 question 1 test client (`tests/phase0/spawn_simobject.py`). Not run against a sim.
- 2026-11-26: Phase 1 core built by Haiku builders, each in an isolated copy, merged and checked by the orchestrator.
  - `src/NoticeToSimPilots.Core`: models, geo maths, ICAO coordinate parser, NOTAM classifier, object planner, reconciler (spawn backoff), SQLite cache, orchestrator, config loader, providers (Notamify, NATS PIB, fixture).
  - `src/NoticeToSimPilots.Sim`: SimConnect P/Invoke, dispatch thread, aircraft tracker, object spawner, airport facilities. Compile-checked, unit-tested for the pure parts, reviewed against the Phase 0 script. Not run.
  - `src/NoticeToSimPilots.App`: console exe, command line, `--no-sim` fakes, localhost viewer (`/`, `/api/status`, `/api/notams`). The sim's Quit message cancels the run, which removes spawned objects.
  - Checks run by the orchestrator: Release build 0 warnings, 227 tests pass, offline end-to-end run (EGLL fixture: 3 live objects, correct status for all 8 NOTAMs).
  - Real-feed check: classifier run over the live NATS UK feed (1,437 NOTAMs). It found 14 obstacle false positives and a "TURNING LOOP RWY .. CLSD" false closure; both fixed and now covered by tests. Final: 334 obstacles, 16 runway closures, 23 taxiway closures (list only).
- 2026-11-28: `NotacProvider` added (test provider, see decisions.md and known-issues.md), wired into config, command line and `ProviderFactory`; `NotamifyJson` helpers made `internal` and shared.
- 2026-11-28: NOTAC provider moved to the delta feed with a persistent mirror (`NotamCache.DeltaApply/DeltaLoad/DeltaState`). The cache is now created in `Program` before the provider. 24 new tests (provider and cache); a mutation check of the cursor-sharing logic failed the expected test.

- 2026-11-29: First sim run analysed (`ntsp-run.log`, `dev-mode.log`). Confirmed on the real sim: facility message id 28 (FACILITY_DATA, the C-header numbering), airport payload at the DWORD layout (`dwSize 60`), runway data decoded well enough to plan both cross placements, NOTAC delta feed works with a real token. Not confirmed: whether runway `HEADING` is true or magnetic (no spawn succeeded). Found: the airport list packet (`dwSize 41068`) was rejected by `ParseAirportList`, so nearby-airport detection returned 0 airports after the 10 s timeout. `ParseAirportList` now finds the record size from the data (see known-issues) and a failed decode logs the packet's first 96 bytes. Two new tests rebuild the 41068-byte packet at 36 and 40 bytes per record; both fail on the old parser. 253 tests pass.

## Next

1. **Re-run on the x64 PC without `--airports`** (pull, `dotnet publish src/NoticeToSimPilots.App -c Release -r win-x64`, same `SIMCONNECT_DLL` and `NOTAC_API_KEY`) with a flight loaded, and send back `ntsp-run.log`. Expected: an `Airport list` line is gone, EGLL and its neighbours are found. If the warning `airport list: cannot decode ...` returns, it now ends with the packet's first bytes; send that line.
   - Spawns will still fail until titles exist (next item). Still to check once one succeeds: that a stock title spawns and stays, and whether the runway heading is true or magnetic.
2. Phase 0 is still open: build the custom SimObject package (`NTSP_ClosureCross` does not exist, so runway crosses will be rejected by the sim), run `spawn_simobject.py`, and answer questions 2-4 in `roadmap.md`.
3. 1 December 2026: apply for the SkyLink free trial (`skylinkapi.com/apply/`), then add a SkyLink provider from its public OpenAPI spec. Worth one email to notams@faa.gov about the FAA feed for the product.
4. Notamify: get a key, run the provider once against the real API, and confirm the status codes for no credits, rate limit and unknown airport (assumed, not seen).
5. Decide what to do about multi-runway NOTAMs and the taxiway closures (Phase 2).
6. Not built: tray icon, settings UI, installer, licence, SimBrief mode, EFB app.
