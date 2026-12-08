# Best-effort principles

- **Parent:** SAN-FILL

Partial useful results are often worth more than aborting the whole operation. ORG-OBS-02
still holds: a partial result is never passed off as a complete one.

## SAN-FILL-01 — Partial outcomes are reported explicitly

A result that is only partly filled says which parts are missing or implausible through the normal API, not only through logs.

- **Type:** constraint
- **Strength:** SHOULD
- **Refines:** SAN-FILL, ORG-OBS-02
- **Rationale:** A caller must be able to tell a complete result from a partial one without reading logs.
- **Status:** active

## SAN-FILL-02 — Optional gaps do not abort

A value the page does not show is returned as null or recorded as a quality issue rather than failing the whole extraction.

- **Type:** policy
- **Strength:** SHOULD
- **Refines:** SAN-FILL
- **Rationale:** One missing optional field should not discard the rest of a useful record.
- **Status:** proposed

## SAN-FILL-03 — Required fields set the floor

When a field the record is useless without cannot be filled, the extraction fails instead of returning the record.

- **Type:** constraint
- **Strength:** SHOULD
- **Refines:** SAN-FILL, ORG-OBS-02
- **Rationale:** Best effort stops where the result would no longer be useful, and an unusable record is better refused than ingested.
- **Status:** proposed
