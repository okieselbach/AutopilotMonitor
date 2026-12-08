# CI workflows

Rules for everything under `.github/`, on top of the repository CLAUDE.md.

- Run `zizmor .` from the repository root before committing a change here. Fix every finding from severity low on, or ignore it in `.github/zizmor.yml` with a reason; the `zizmor` job in `action-pins.yml` runs the same check on every push.

Maintainer rules (private submodule): @../internal/claude/ci.md
