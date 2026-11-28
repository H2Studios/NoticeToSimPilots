# NoticeToSimPilots

## What this project is

A planned Windows add-on for Microsoft Flight Simulator 2024. A background tray app fetches real-world NOTAMs for the airports near the aircraft and shows the operationally important ones in the sim as SimObjects (runway closure crosses, taxiway barriers, cranes and obstacles). A viewer lists every NOTAM, including the ones that can't be drawn. Later phases add a SimBrief flight plan mode and an in-sim EFB app. The product is meant for commercial release at a small one-time fee.

Status: Phase 1 core is written in C# / .NET 10 (LTS) and passes its unit tests and an offline end-to-end run on the ARM64 dev laptop. Nothing sim-facing has been run yet (no MSFS here). The plan is in `docs/README.md`, `docs/research.md`, `docs/features.md`, `docs/architecture.md` and `docs/roadmap.md`; current state and next steps are in `docs/progress.md`. Phase 0 in `docs/roadmap.md` (throwaway tests that answer four go/no-go questions) is still open. Each phase counts as done when it meets the definition of done written for it in the roadmap.

Build and test: `dotnet build NoticeToSimPilots.sln -c Release` then `dotnet test tests/NoticeToSimPilots.Tests -c Release`. Offline run: `dotnet run --project src/NoticeToSimPilots.App -c Release -- --provider fixture --no-sim --lat 51.47 --lon -0.46 --airports EGLL`. API keys come from environment variables only (`NOTAC_API_KEY` for the test provider `--provider notac`, `NOTAMIFY_API_KEY`, `SIMCONNECT_DLL`).

## Rules

- You (the main session) are the orchestrator. You plan, write briefs and check results. You don't do bulk work yourself when a worker can do it.
- Workers are subagents on Haiku (`builder`, `reviewer`). Every brief states the goal, the files to read, and a "Done when:" check that can be run or seen. A brief gives each constant or formula once, never both.
- Before accepting any worker's output, run its check yourself. If it fails, send it back with the failure. Never pass on a worker's report unchecked.
- For parsers and classifiers, also run the output over a real data sample. For Sim-layer code, have `reviewer` compare it with `tests/phase0/spawn_simobject.py` before merging.
- Start of every session: read CLAUDE.md and the three docs in `docs/`. End of every session: update `docs/progress.md`, add new decisions and gotchas, and propose skill edits with the evidence from this session. The user approves them before you apply them (use the `reflect` skill).
- Search code with the Grep tool, not shell `grep`. An unquoted `>` in a shell pattern creates a file. Run `git status` before finishing and delete any stray file after checking it is empty.

## Folder map

```
NoticeToSimPilots/
├── CLAUDE.md                 this file
├── .gitattributes
├── .gitignore
├── NoticeToSimPilots.sln
├── Directory.Build.props     net10.0, nullable, implicit usings for every project
├── src/
│   ├── NoticeToSimPilots.Core/   pure logic: models, geo, parsing, classifier, planner, reconciler, cache, providers, orchestrator, config
│   ├── NoticeToSimPilots.Sim/    SimConnect P/Invoke layer (needs x64 and MSFS to run)
│   └── NoticeToSimPilots.App/    console exe: Program, CommandLine, SimWiring, NoSim fakes, Viewer/ (localhost web page)
├── fixtures/                 sample provider JSON/XML and airports.json for offline runs
├── docs/
│   ├── README.md             overview and feasibility summary
│   ├── research.md           sim limits, NOTAM sources, EFB, SimBrief, open questions
│   ├── features.md           behaviour per NOTAM type, modes, apps, non-goals
│   ├── architecture.md       proposed components, data flow, performance budget
│   ├── roadmap.md            phases 0-6 with definitions of done, risks
│   ├── progress.md           current state / done / next
│   ├── decisions.md          dated decisions with reasons
│   └── known-issues.md       gotchas: symptom and workaround
├── tests/
│   ├── NoticeToSimPilots.Tests/  xUnit tests for Core, Sim (pure parts) and App
│   └── phase0/               throwaway sim tests: spawn_simobject.py (question 1) and its logic test
├── .claude/
│   ├── settings.json         project settings (auto-compact threshold)
│   ├── agents/
│   │   ├── builder.md        Haiku worker: implements a brief, runs its check
│   │   └── reviewer.md       Haiku worker: checks a diff against a brief
│   └── skills/
│       └── reflect/SKILL.md  end-of-session review
└── .serena/                  Serena MCP project config (untracked)
```
