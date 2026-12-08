# Browser intent

- **Scope:** browser (`src/Sanare.Core/Browser/**`)
- **Inherits:** organization, Sanare
- **Status:** active

## SAN-BROWSER-01 — Pluggable backends with fallback

Browser backends are interchangeable behind one session interface, and launching tries them in order until one starts.

- **Strength:** SHOULD
- **Refines:** ORG-OOB-01
- **Rationale:** No single stealth browser is available or licensed everywhere, so a missing backend should not stop extraction.
- **Status:** active

## SAN-BROWSER-02 — Tooling installs and updates itself

Sanare installs and updates its browser tooling on first use, from versions pinned in the repository and kept current automatically.

- **Strength:** SHOULD
- **Refines:** ORG-OOB-01, ORG-EVOL-01
- **Rationale:** Stealth browsers must stay current to stay useful, and manual installation is a barrier to a first run.
- **Status:** active
