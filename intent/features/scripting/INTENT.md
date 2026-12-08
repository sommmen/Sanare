# Scripting intent

- **Scope:** scripting (`src/Sanare.Core/Scripting/**`, `src/Sanare.ScriptHost/**`)
- **Inherits:** organization, Sanare
- **Status:** active

## SAN-SCRIPT-01 — Only committed scripts run

A script runs from the latest commit of the script store in its own process, so uncommitted edits never run.

- **Strength:** SHOULD
- **Refines:** SAN-ONCE
- **Rationale:** Runs stay reproducible and every script version has a history explaining why it changed.
- **Status:** proposed

## SAN-SCRIPT-02 — Repairs are bounded and reported

A script is rewritten at most a limited number of times per window, and the result says when a repair happened.

- **Strength:** SHOULD
- **Refines:** SAN-HEAL, ORG-FRUGAL, ORG-OBS-02
- **Rationale:** An unbounded or silent repair loop spends model budget and hides that a site changed.
- **Status:** proposed
