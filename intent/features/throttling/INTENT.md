# Throttling intent

- **Scope:** throttling (`src/Sanare.Core/Throttling/**`)
- **Inherits:** organization, Sanare
- **Status:** active

## SAN-THROTTLE-01 — Per-host pacing and backoff

Page navigations are paced per host and back off when a site answers with a rate limit or error.

- **Strength:** SHOULD
- **Refines:** ORG-OOB-01
- **Rationale:** Sanare should not hammer a site or get banned, and the pacing must work without the caller configuring it.
- **Status:** active

## SAN-THROTTLE-02 — A rate limit is not a changed page

A throttled or challenged response is reported as throttling and never triggers a script repair.

- **Strength:** SHOULD
- **Refines:** SAN-HEAL, ORG-FRUGAL, ORG-OBS-02
- **Rationale:** Rewriting a working script because a site said slow down wastes budget and corrupts a good script.
- **Status:** proposed
