# Autopilot Monitor

Rules that apply to every change in this repository. Each project has its own CLAUDE.md with the rules that apply only there (`src/Agent/`, `src/Backend/`, `src/Shared/`, `src/Web/`, `src/McpServer/`, `.github/`); it loads when you work in that folder.

## Where knowledge lives

| Content | Location |
|---|---|
| Customer documentation (GitBook, also the MCP `search_docs` corpus) | separate repo `../autopilotmonitor-docs` |
| Concept docs: invariants, mechanisms, architecture | `internal/docs/` (private submodule), start at `internal/docs/index.md` |
| Decisions, including "we will not build X" | `internal/decisions.md` |
| Plans, backlog, lessons | `internal/work/` |
| Infrastructure and operator scripts (no credentials in scripts) | `infra/` (private submodule) |
| Skills | `.claude/commands/` (private submodule) |

Before you change an area, read its decisions and concept docs: most of its constraints are not visible in the code.

## Working style

- Done means verified: run the tests and gates of every project you touched and show the result; where behaviour could regress, diff against `main`. One grep is never proof of absence.
- Fix the root cause. Keep the change minimal unless the cause is structural (duplicated state, inconsistent patterns); then fix the structure.
- Reuse before you write: search for an existing helper by what it does (its key call, literal or regex), not by a guessed name. Web helpers live in `lib/` (route-only ones in a `lib/` beside the route), backend helpers in `Functions/Helpers/`.

## Hard rules

- This repository is public: never put real customer domains, tenant names, tenant or device identifiers into code, tests, commits, comments or public docs.
- Stage explicit file lists; never `git add -A` or a directory. Submodules (`internal/`, `infra/`, `.claude/commands/`): commit inside the submodule first, then bump the gitlink. Pushing is the user's call.
- The about, terms and privacy pages (`src/Web/autopilot-monitor-web/app/{about,terms,privacy}/`) state facts customers rely on: verify every claim against the code and update them in the same change as the fact they describe.

## Gates

Before done: `dotnet build AutopilotMonitor.sln` (warnings are errors, unused private members included: fix them, never suppress; only the NU1901–NU1904 advisories stay warnings); in web and MCP `npm run lint -- --max-warnings 0` and `npm run knip`; repo-wide `npm --prefix tools/quality run dup`. CI only reports these.

Code comments and everything that carries knowledge are in English.

Private half (process, operations, maintainer rules): @../internal/CLAUDE.md
