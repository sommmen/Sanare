# Extraction intent

- **Scope:** extraction (`src/Sanare.Core/Extraction/**`, `docs/extraction-schemas.md`)
- **Inherits:** organization, Sanare
- **Status:** active

## SAN-EXTRACT-01 — Required means present and filled

A schema's required property must be present and filled, not null, blank or empty, to count as met.

- **Strength:** SHOULD
- **Refines:** SAN-SCHEMA, SAN-FILL-03
- **Rationale:** A record without the title or id it is useless without should fail fast instead of being ingested.
- **Status:** active

## SAN-EXTRACT-02 — Implausible optional values are recorded, not fatal

A value that fails a keyword check on an optional property stays in the result and is listed as a quality issue instead of failing the page.

- **Strength:** SHOULD
- **Refines:** SAN-FILL-01, SAN-FILL-02
- **Rationale:** One implausible optional value should neither cost a script rewrite nor discard the rest of the record.
- **Status:** active
