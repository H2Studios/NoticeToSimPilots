# Decisions

Newest first. Each entry: date, decision, why.

## 2026-11-28: Target .NET 10 (LTS), not .NET 8

- **Decision:** All projects target `net10.0` (set once in `Directory.Build.props`); `Microsoft.Data.Sqlite` is `10.0.*`. Replaces the ".NET 8" choice of 2026-11-26.
- **Why:** .NET 8 reached end of support on 2026-11-10, so a paid release on it would ship an unpatched runtime. .NET 10 is the current LTS (about three years of support). .NET 11 shipped on 2026-11-10 but is a short-term release (24 months) and nothing here needs its features. The sim has not been run yet, so this is the cheapest time to move.
- **Consequence:** both the ARM64 laptop and the x64 sim PC need the .NET 10 SDK. Check the end-of-support date on Microsoft's support policy page before the first release.

## 2026-11-28: NOTAC is the test NOTAM source

- **Decision:** `--provider notac` (`NotacProvider`) is what we test with, alongside the offline fixture. Keyed by `NOTAC_API_KEY` (a `lb_` token issued on request). It is a **test provider and does not ship**: its terms for a commercial product are unchecked. Notamify stays the intended paid source.
- **Why:** NOTAC covers every airport, not just the UK like NATS PIB, and it has a documented REST API. The URLs we were given (`notac.aero/api/search-notams/`, `.../notam-delta/`) are docs pages; the endpoint used is `GET https://notac.aero/api/v1/notam/delta/` (3 credits a request, whatever the row count). The Free plan has 1,000 credits a month.
- **Delta sync instead of re-fetching:** the first call for an airport has no cursor and loads what is in force; every later call hands back the stored cursor and gets only what changed (withdrawn NOTAMs come as slim rows and are deleted). Rows and one cursor per airport live in the existing `ntsp-cache.db` (tables `delta_notam`, `delta_sync`), apart from the TTL snapshot tables, so a restart or another provider's snapshot write cannot desync them. Each series is applied in one transaction, so a failure leaves the old cursor and rows.
- **One request for many airports:** airports on the same cursor are fetched together (`location=A,B,C&cursor=...`), and after each fetch every group that finished is stored under the first finished group's cursor, so airports fetched together keep sharing one cursor. Steady state is one request (3 credits) per fetch instead of 2 credits per page per airport. **This assumes a cursor is a position in the change log and not tied to one `location` filter.** The docs call it opaque and say nothing either way; the doc's two example cursors decode to a timestamp and an id. If the server refuses a stored cursor (400/404/410) the provider logs a warning and does a full sync of those airports.
- **Daily full sync:** the docs advise a slow full reconcile because a NOTAM that stops matching the filter, or one that was upcoming at the first sync, leaves no change event. An airport whose last full sync is 24 hours old is synced from scratch.
- **Safety:** `next` links are followed (delta paging needs them) but only on the configured host, so the token cannot be sent elsewhere. At most 100 pages (300 credits) per request series; a series cut short keeps its mid-sync cursor and carries on next fetch.
- **Mapping shortcuts:** `Affected` is left empty and `IsEstimated` is false, so runway and taxiway closures come from the classifier's text rules, and obstacles from NOTAC's `q_code` (`QOB**`). Cancellation rows (`notam_type` C) are dropped. Expired NOTAMs are not returned (the mirror can hold them until the next full sync).

## 2026-11-26: Phase 1 build choices

- **Language and platform:** C# / .NET 8, four projects (Core, Sim, App, Tests). Written on the ARM64 laptop, built and tested on the x64 PC. Core has no Windows or sim dependency so all its logic is unit-tested here.
- **SimConnect by P/Invoke, no managed SDK library.** Same reason as the Python test client: guarantees `_EX1`, builds on any machine, needs the DLL only at run time (`SIMCONNECT_DLL`).
- **Facility messages are decoded by shape, not by fixed ids.** The doc pages and the C header disagree (FACILITY_DATA / END ids 29/30 vs 28/29; `bool` vs DWORD for `IsListItem`), so the payload offset is derived as message length minus the expected payload (airport 20 bytes, runway 44 bytes) and the airport-list record size is derived (33 or 36 bytes). Unverified until the first x64 run.
- **NOTAM sources go through `INotamProvider`.** Notamify is implemented from the vendor docs (V2, `Authorization: Bearer`, at most 5 airports per request, 20 requests a minute) but never called live. NATS UK PIB (keyless, UK only, undocumented feed) is **dev and test only and never ships**. A fixture provider runs offline. SkyLink comes later.
- **A provider's Q-code decides what is an obstacle** (`QOB**`). The word match (CRANE, MAST...) is only a fallback when there is no Q-code. In the live UK feed all 334 real obstacle NOTAMs are `QOB**`, and navaid or tower NOTAMs that mention a crane in passing caused 14 false positives.
- **Viewer is `HttpListener` on localhost only**, no file serving, page built with `textContent` only, and the "not for real-world navigation" banner is always shown.
- **API keys come from environment variables only**, never from config files or the repo.
- **Build workflow:** each Haiku builder works in its own copy of the repo; the orchestrator merges only the files that builder owns and runs build and tests itself. `merge.ps1` resets file timestamps after copying (see known-issues).

## 2026-11-24: Phase 0 test client is a Python script calling SimConnect.dll directly

- **Decision:** `tests/phase0/spawn_simobject.py` uses only the Python standard library (`ctypes`) and calls `SimConnect_AICreateSimulatedObject_EX1` in the MSFS 2024 SDK's `SimConnect.dll` directly. It does not use the python-SimConnect package or the managed C# library.
- **Why:** Python is already installed here and nothing needs building. The python-SimConnect package bundles an MSFS 2020 DLL that has no `_EX1` export, and the managed library needs the SDK at build time. Calling the DLL at run time means the file builds anywhere and only needs the SDK on the PC with the sim. The test answers a question about the sim, not about a language.
- **Not decided at the time:** the tray app's language. Settled on 2026-11-26: C# / .NET 8 (see the entry above).

## 2026-11-23: Orchestrator and worker setup

- **Decision:** The main session plans, writes briefs and checks results. Bulk work goes to Haiku subagents (`builder`, `reviewer`) in `.claude/agents/`.
- **Why:** Keeps the main session's context for planning and checking, and every worker output passes a check the orchestrator runs itself.
