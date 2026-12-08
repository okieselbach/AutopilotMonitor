# Agent

Rules for the on-device agent (V2, BootstrapMsi, SummaryDialog), on top of the repository CLAUDE.md. Check every change to the decision core against `internal/docs/agent/architecture-principles.md`.

- The agent projects stay on .NET Framework 4.8: customer devices run the agent on the in-box framework and nothing is installed for it. They build and test only on Windows.

Maintainer rules (private submodule): @../../internal/claude/agent.md
