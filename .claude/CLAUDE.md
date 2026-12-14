# Autopilot Monitor

Rules that apply to every change in this repository. Each project has its own CLAUDE.md with the rules that apply only there (`src/Agent/`, `src/Backend/`, `src/Shared/`, `src/Web/`, `src/McpServer/`, `.github/`); it loads when you work in that folder.

## Working style

- Done means verified: run the tests and gates of every project you touched and show the result; where behaviour could regress, diff against `main`. One grep is never proof of absence.
- Fix the root cause. Keep the change minimal unless the cause is structural (duplicated state, inconsistent patterns); then fix the structure.
- Reuse before you write: search for an existing helper by what it does (its key call, literal or regex), not by a guessed name. Web helpers live in `lib/` (route-only ones in a `lib/` beside the route), backend helpers in `Functions/Helpers/`.

## Gates

Before done: `dotnet build AutopilotMonitor.sln` (warnings are errors, unused private members included: fix them, never suppress; only the NU1901–NU1904 advisories stay warnings); in web and MCP `npm run lint -- --max-warnings 0` and `npm run knip`; repo-wide `npm --prefix tools/quality run dup`. CI only reports these.

Code comments and everything that carries knowledge are in English.

Private half (where knowledge lives, hard rules, process, operations, maintainer rules): @../internal/CLAUDE.md
