# LLM intent

- **Scope:** llm (`src/Sanare.Core/Agents/**`)
- **Inherits:** organization, Sanare
- **Status:** active

## SAN-LLM-01 — Completions routed through OmniRoute

Model calls go through the OmniRoute gateway by alias, with the Copilot harness hosting the agent.

- **Strength:** SHOULD
- **Rationale:** One gateway owns model choice, fallback and quota, so the library names an alias rather than a vendor model.
- **Status:** active

## SAN-LLM-02 — Agents get only the tools they need

Agents may call the browser tool server only, and the harness's built-in shell and file tools are rejected.

- **Strength:** SHOULD
- **Rationale:** An agent browsing untrusted pages should not be able to touch the host machine.
- **Status:** proposed
