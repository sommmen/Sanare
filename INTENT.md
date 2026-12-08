# Sanare intent

- **Scope:** sommmen/Sanare
- **Inherits:** [organization](https://github.com/sommmen/stallions/blob/main/intent/organization/INTENT.md)@aa10821c
- **Status:** active

Strategic intent for this repository. The organization intent applies unless an entry
here refines it or an accepted exception bends it. Feature intent lives in
[`intent/features/`](intent/features/). Managed with the `strategic-intent` skill.

## SAN-FILL — Best-effort data filling

Data filling produces the most useful valid result possible, even when some data cannot be filled, and says explicitly what was left unfilled.

- **Strength:** SHOULD
- **Rationale:** Partial useful results are often more valuable than aborting the whole operation.
- **Details:** [principles/best-effort.md](intent/principles/best-effort.md)
- **Status:** active

## SAN-ONCE — Author once, rerun without a model

An agent writes the extraction script once and every later run executes only the committed script, spending no model tokens.

- **Strength:** SHOULD
- **Refines:** ORG-FRUGAL
- **Rationale:** Model calls are slow, costly and non-deterministic, while a committed script is cheap and repeatable.
- **Status:** active

## SAN-HEAL — Scripts that break are repaired

When a site changes and a script stops matching its schema, the agent repairs it instead of leaving the failure to the owner.

- **Strength:** SHOULD
- **Refines:** ORG-AUTO
- **Rationale:** A scraper that needs a human after every site change defeats the point of having an agent write it.
- **Status:** active

## SAN-SCHEMA — Schema-driven output

Every extraction returns data shaped by a schema the caller defines, and output that does not match it is not accepted.

- **Strength:** SHOULD
- **Rationale:** A caller can rely on the shape of the data without inspecting each page's result.
- **Status:** active
