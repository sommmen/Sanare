# Sample intent

- **Scope:** sample (`samples/**`, `canary/**`)
- **Inherits:** organization, Sanare
- **Status:** active

## SAN-SAMPLE-01 — Progressive complexity

Samples demonstrate gradually more complex flows rather than one comprehensive implementation.

- **Strength:** SHOULD
- **Refines:** ORG-EVAL-03, ORG-OOB
- **Rationale:** Users understand individual capabilities more easily than one comprehensive example.
- **Status:** active

## SAN-SAMPLE-02 — Visible execution

Each sample makes its steps and results visible.

- **Strength:** SHOULD
- **Refines:** ORG-OBS-04
- **Rationale:** A demonstration should explain behavior, not merely prove that execution succeeded.
- **Status:** active

## SAN-SAMPLE-03 — One sub-command per use case

The sample app exposes each public entry point as its own sub-command that runs without arguments.

- **Strength:** SHOULD
- **Refines:** ORG-EVAL-02, ORG-OOB-01
- **Rationale:** An evaluator can try one capability at a time with a single documented command.
- **Status:** active
