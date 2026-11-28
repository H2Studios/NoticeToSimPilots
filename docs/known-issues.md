# Known issues

Gotchas found while working on this project. Each entry: a `##` heading, then **Symptom:** and **Workaround:** lines.

## This machine cannot run the sim tests

**Symptom:** `spawn_simobject.py` fails with `[WinError 193] %1 is not a valid Win32 application`, or cannot find `SimConnect.dll`.
**Workaround:** This machine is Windows on ARM64 and is for development only. It has ARM64 Python and .NET, and no MSFS, SDK or SimConnect.dll, and `SimConnect.dll` is x64 only. Build and test on the separate Windows x64 PC that runs MSFS 2024: use x64 Python there for the Phase 0 scripts, and build any later .NET code there as `win-x64`. Move code between the two machines through git. Logic tests (`test_spawn_simobject.py`) run on either.

## Sim facts in the C# code that have never been checked against a real sim

**Symptom:** Checked on the first x64 run (2026-11-29): facility message id 28 (the C-header numbering) with a DWORD header, the airport payload, the runway payload (cross placements were planned from it) and the export name `SimConnect_RequestFacilitiesList` all work. **Airport list:** a 41068-byte packet was rejected by the old rule "record size = body / `dwArraySize`", so nearby-airport detection found 0 airports and `--airports` was needed. The body (41040 bytes) divides by both 36 (packed, as the docs list the struct) and 40 (aligned), and `dwArraySize` was not logged, so the true layout is still unknown. Still unchecked: whether runway `HEADING` is true or magnetic.
**Workaround:** `SimMessages.ParseAirportList` tries the `dwArraySize` size, then every size 33..64 that divides the body, and keeps the first where all records have a printable ident and a lat/lon in range. This is a guess from one packet size and has not run on the sim. If it fails again the log line `airport list: cannot decode ...` ends with the packet's first 96 bytes; use them to fix the size and delete the scan. Until then `--airports EGLL,...` pins airports by hand.

## Runway crosses are rejected by the sim

**Symptom:** The runway-closed crosses spawn with the title `NTSP_ClosureCross`, which does not exist, so the sim returns `CREATE_OBJECT_FAILED` and the viewer shows "spawn failed" for those NOTAMs. Seen on the first sim run (2026-11-29): the stock crane title `Construction_BigCrane01` is rejected the same way (8 obstacles at EGLL, retried about every 30 s). That title is not in the `dev-mode.log` either, so it probably does not exist in MSFS 2024 rather than failing for another reason.
**Workaround:** Build the custom SimObject package (Phase 0), or find a stock title that exists in this install and set it under `ObjectTitles` in `appsettings.json`. Until then only the offline log shows what would be drawn.

## One runway per NOTAM

**Symptom:** A NOTAM such as "RWY 09L/27R AND RWY 09R/27L CLSD" gets only the first runway's crosses.
**Workaround:** None yet. Known shortcut in `NotamClassifier`; the NOTAM is still listed in the viewer.

## Pinned airports can be dropped

**Symptom:** When 20 or more airports are near the aircraft, the scope is capped at 20 nearest-first, which can drop a pinned airport. The viewer status shows "Showing the nearest 20 airports".
**Workaround:** Raise the cap in `Orchestrator` or reduce `FetchRadiusNm`.

## Notamify behaviour is assumed

**Symptom:** The status codes for no credits (402?), rate limit (429) and an unknown airport (404?) were taken from the docs and never seen. The provider has only been tested against sample JSON with a stubbed HTTP handler.
**Workaround:** Run it once with a real key (`NOTAMIFY_API_KEY`) and compare. Its terms on end users bringing their own key are still unclear.

## NOTAC provider was written from its docs and never saw a real row

**Symptom:** Only a fake token has been sent (live answer on the delta endpoint: `401 Invalid API token.`, mapped correctly). The row field names (`effective_start`, `text`, `q_code`, `raw`, `geography`, `location.icao_code`, `notam_type`, `record_archived_at`) come from the docs. Three things are assumed and could cost credits if wrong: (1) a cursor works with a different `location` list than the one that made it (airports share cursors); (2) a refused cursor answers 400, 404 or 410; (3) `next_cursor` is present on the last page. Credit use is unmeasured.
**Workaround:** On the first run with a real token, run with `--airports EGLL,EGKK` past two fetches (the TTL is `FetchTtlMinutes`, 15 by default, and it persists across restarts; set it to 1 in a copy of `appsettings.json` and pass `--config` to see it quickly) and read the log: the second fetch should be one request and the `NOTAC credits remaining` line should drop by 3. Compare one airport with the NOTAC site (NOTAM count, a runway closure's runway id, an obstacle's position). A `NOTAC refused the stored cursor` warning on every fetch means assumption (1) is wrong: the fix is one cursor per airport. To start over, delete `ntsp-cache.db` or run with `--db` pointing at a new file.

## `Copy-Item` keeps old timestamps and MSBuild then ignores the file

**Symptom:** After copying a builder's files into the repo the build fails (for example `CS0117`) or an old DLL is used, because the copied file's timestamp is older than the build output.
**Workaround:** Reset `LastWriteTime` after copying (the scratchpad `merge.ps1` does), or rebuild with `--no-incremental`.

## Application Control policy can block the Sim DLL in a copy

**Symptom:** In a builder's scratchpad copy, 39 `SimMessages` tests failed with "An Application Control policy has blocked this file" (0x800711C7) when loading the Sim assembly. It did not happen in the real repo (227 pass).
**Workaround:** `SimWiring.cs` is the only App code that touches the Sim assembly, so `--no-sim` never loads it. If it comes back, run the tests from the real repo path.

## MSFS 2024 docs `.htm` pages return 404

**Symptom:** Links like `docs.flightsimulator.com/msfs2024/html/6_Programming_APIs/...htm` return 404 when fetched by a script, including the `_EX1` page linked from `research.md`.
**Workaround:** Fetch the markdown copy instead: `https://docs.flightsimulator.com/msfs2024/retail/programming-apis/simconnect/api-reference/<section>/<lowercase function name>/index.md`. Sections seen: `ai-object`, `general`, `events-and-data`, `structures-and-enumerations`.
