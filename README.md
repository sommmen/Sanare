# Sanare

Sanare is a draft-first .NET library for schema-driven, self-healing product-data extraction. It uses the [Microsoft Agent Framework](https://learn.microsoft.com/en-us/agent-framework/overview/?pivots=programming-language-csharp) to author, version, execute, evaluate, and repair extraction plans while preferring efficient network and structured-data acquisition before escalating to Playwright.

## Documentation

- [Technical design](docs/sanare/tech-design.md) — canonical architecture, operational decisions, and delivery milestones.
- [Feature specifications](docs/features/overview.md) — ordered implementation index and component specifications.
- [Agent Framework and OmniRoute integration](docs/features/agent-framework-integration.md) — proposed packages, configuration, and failure behaviour for plan authoring and healing (awaiting approval).
- [Product idea](ideas/sanare/draft.md) — goals, reference scenarios, and MVP boundaries.

## Scope

The initial reference scenarios cover Lenovo tablet-list pagination and product/spec-table extraction. The design supports typed schema outputs, offline fixture-based validation, Git-backed plan history, source-level LLM budgets, adaptive request pacing and caching, and OpenTelemetry/Aspire-compatible observability.

## Current status: v0.1 foundation

This repository currently implements a **v0.1 foundation**: the project skeleton, the core domain/engine contracts, a deterministic offline execution path, the complete local Git-backed approved-plan repository with an approval-tag resolver over it, the on-disk fixture corpus, and the governed HTTP acquisition pipeline with deterministic browsing identity composition, consent-wall handling, and compliance reporting. Both runners now exist side by side: `FixtureScrapeRunner` stays fixture-backed for offline work, while `AcquisitionScrapeRunner` wires live governed HTTP acquisition and the identity boundary into the same request → plan → execute → materialize path. A `Sanare.Browser` project now composes the double-opt-in browser tier (gate, pool, page scope, wait strategy, interactions, resource blocking, cookie hand-off, and the DR-014 manual challenge hand-off) behind `AcquisitionPipelineFactory.CreateBrowser(...)` and a `TieredContentAcquirer` that never falls back between tiers. Its tagged real-Chromium integration suite serves deterministic local test pages through Kestrel, exercising rendered acquisition, interactions, resource blocking, pool lifecycle, and manual challenge hand-off. The `PlanExecutor` now also supports structured-data extraction (`JsonPath`, `XPath`, `RegexCapture`, HTML-to-text flattening, and item collections via `ExecuteMany`), proven end to end by `samples/Sanare.Samples.Lenovo` (see [its README](samples/Sanare.Samples.Lenovo/README.md)): `detail --offline` and `list --offline` print schema-valid JSON for two real, committed Lenovo fixture pages with zero network access, driven entirely by hand-written plan JSON with no Lenovo-specific logic in sample C#. Pagination streaming (`StreamAsync` over `PaginationDriver`: next-link, page-number, offset, and cursor strategies with de-duplication, loop detection, and caps) is available through both runners. Plan authoring/healing, live acquisition for the sample, and browser-driven pagination remain unimplemented — see [What's intentionally unimplemented](#whats-intentionally-unimplemented).

### Project structure

| Project | Purpose |
| --- | --- |
| `src/Sanare.Abstractions` | Core domain and engine contracts: `ScrapeRequest`/`ScrapeResult`/`ScrapeStatus`, the `IScrapeRunner` execution interface, extraction-plan models, the closed `PlanOperation` vocabulary, schema attributes, diagnostics, and quality/provenance types. No infrastructure dependencies. |
| `src/Sanare.Core` | The v0.1 engine and local infrastructure: schema derivation/coercion/materialization, an AngleSharp-backed HTML document adapter, a narrow `PlanExecutor`, `FixtureScrapeRunner`, the Git-backed plan repository and resolver, observability primitives, and an on-disk fixture corpus with mandatory redaction and DR-011 retention. |
| `src/Sanare.Http` | The governed HTTP acquisition pipeline and browsing-identity components: `GovernedContentAcquirer`, per-host pacing, `robots.txt` enforcement, retries and circuit breaking, conditional caching, deterministic profile headers, profile-coherence validation, host-scoped consent cookies, consent and wall classification, credential-free compliance reports, and the network-backed `AcquisitionScrapeRunner`. |
| `src/Sanare.Browser` | The double-opt-in Playwright browser tier: tier gate, browser pool, page scope, wait strategies, interactions, resource blocking, cookie hand-off, `BrowserContentAcquirer`, `TieredContentAcquirer`, and the DR-014 `PlaywrightChallengeHandoff`, composed through `AcquisitionPipelineFactory.CreateBrowser(...)`. |
| `tests/Sanare.Abstractions.Tests` | Contract tests for request validation, the operation catalog, diagnostics sanitization, and the approved public API surface. |
| `tests/Sanare.Core.Tests` | Unit and integration-style tests for schema execution, fixture capture/redaction/normalization/retention, Git-backed plan storage and resolution, plan serialization/validation, pagination strategies and streaming, observability, and deterministic zero-socket offline replay. |
| `tests/Sanare.Http.Tests` | Unit, architecture, and API-surface approval tests for the governed acquirer, robots, politeness, resilience, caching, redirects, discovery, browsing identities, consent handling, and the acquisition runner. |
| `tests/Sanare.Browser.Tests` | Unit gating tests plus a tagged real-Chromium integration suite against a Kestrel-served deterministic test site, covering rendered acquisition, interactions, resource blocking, pool lifecycle, and manual challenge hand-off. |
| `samples/Sanare.Samples.Lenovo` | Console sample proving the product claim against two real, committed Lenovo fixture pages: `detail --offline`, `list --offline`, and `validate` commands, typed `TabletListing`/`TabletProduct`/`ProductSpecification` schemas, and two hand-written `StructuredData` plans. No Lenovo selector/XPath/JSON-path logic in its C#. See [its README](samples/Sanare.Samples.Lenovo/README.md). |
| `tests/Sanare.Samples.Lenovo.Tests` | Schema derivation, offline command integration tests against golden JSON, and the architecture-guard test enforcing the sample's no-selectors-in-C# boundary. |

### Engine execution path (v0.1)

Two runners share the same pipeline shape and differ only in how content is acquired.

`FixtureScrapeRunner` — deterministic, offline, zero-socket:

```
ScrapeRequest
  → RequestValidator            (URL/source-id/freshness/culture validation, MaxItems clamping)
  → schema derivation            (reflect TSchema → FieldPlan-compatible schema shape)
  → IExtractionPlanProvider      (looks up a hand-authored ExtractionPlan for the source)
  → IFixtureContentProvider      (looks up deterministic fixture HTML; stand-in for live acquisition)
  → IPlanExecutor                (executes locator/transform steps against the HTML document)
  → schema validation/materialization
  → ScrapeResult<TSchema>        (status, payload, diagnostics, provenance)
```

`AcquisitionScrapeRunner` — live, governed, identity-bearing:

```
ScrapeRequest
  → RequestValidator            (URL/source-id/freshness/culture validation, MaxItems clamping)
  → schema derivation            (reflect TSchema → FieldPlan-compatible schema shape)
  → IExtractionPlanProvider      (looks up the approved ExtractionPlan for the source)
  → IBrowsingIdentityProvider    (composes a coherent per-source identity for the plan's tier)
  → IContentAcquirer             (governed HTTP: robots, pacing, retries, breaker, cache)
                                 (consent walls trigger exactly one re-composed retry)
  → IPlanExecutor                (executes locator/transform steps against the HTML document)
  → schema validation/materialization
  → ScrapeResult<TSchema>        (status, payload, diagnostics, provenance)
```

`StreamAsync` on both runners wraps the same path in `PaginationDriver`, which follows the plan's `NextLink`, `PageNumber`, `Offset`, or `Cursor` strategy page by page, executes the item collection through `ExecuteMany`, de-duplicates items, detects loops, and stops at the configured page/item/time caps with partial-result reporting.

The minimal runner example remains usable with hand-authored plans through `InMemoryExtractionPlanProvider` and deterministic content through `InMemoryFixtureContentProvider`. The repository also includes the local Git-backed approved-plan repository/resolver and an independent on-disk fixture corpus.

`HttpContentAcquirer` supports GET-only HTTPS requests by default, streamed 16 MiB response limits, response-header normalization, content-type validation, charset detection, fixture capture, and zero-socket fixture replay. `GovernedContentAcquirer` wraps that transport with the policy layer — per-host token buckets and politeness gaps, `robots.txt` enforcement evaluated before any token is consumed, retries with `Retry-After` handling and full-jitter backoff, a block/challenge circuit breaker, and conditional HTTP caching — composed by `AcquisitionPipelineFactory`. `Sanare.Http` supplies coherent, deterministic profile headers and host-scoped consent cookies through an explicit request-identity projection, detects supported consent walls and terminal CAPTCHA/login/paywall states, and accumulates credential-free compliance reports.

The Git repository stores versioned plans under a write lease with monotonic approval tags, and exposes plan history, diffs, heal branches, fast-forward promotion, rollback-by-name, diagnosis notes, and heal-branch pruning. The fixture corpus captures redacted, size-capped responses, deduplicates normalized content, rewrites its manifest atomically, applies DR-011 pyramid retention, and supports bounded slicing and offline replay without network access.

### Requirements

- .NET SDK 10.0 or later (`net10.0` target framework, `LangVersion` 14.0).

### Build

```powershell
dotnet build Sanare.slnx
```

### Test

```powershell
dotnet test Sanare.slnx
```

### Format check (CI-friendly)

```powershell
dotnet format Sanare.slnx --verify-no-changes
```

All three commands are expected to run clean (0 warnings/errors) against the current codebase; `TreatWarningsAsErrors` and `EnableNETAnalyzers` are enabled solution-wide via [Directory.Build.props](Directory.Build.props).

### What's intentionally unimplemented

The following are explicitly out of scope for v0.1 or remain incomplete:

- Plan authoring, LLM-assisted plan generation, and self-healing/repair workflows. The repository primitives those workflows need (heal branches, promotion, rollback, diagnosis notes) ship; the agent-driven workflow that drives them does not.
- Redirect policy and `llms.txt` discovery are implemented and tested, but neither is consulted yet by `GovernedContentAcquirer` or any runner.
- The git CLI backend for plan storage is descoped by decision rather than pending — DR-003 makes it an environment accommodation, not a functional requirement. Plan blame and merge/conflict resolution remain deferred (see [docs/features/script-repository.md](docs/features/script-repository.md) and [docs/features/plan-resolver.md](docs/features/plan-resolver.md)).
- Schema-aware validation at the repository commit boundary and plan authoring integration; commits already run structural validation, including version-2 compatibility, URL-template placeholder binding when request parameters are available, `MaxItems` bounds, and non-backtracking regex validation (see [docs/features/extraction-plan-model.md](docs/features/extraction-plan-model.md)).
- Browser pagination execution (`LoadMoreButton` and `InfiniteScroll`): both strategies are declared and validated, but `PaginationDriver` does not drive them yet. Pagination also still lacks WireMock retry/pacing integration tests and durable `PaginationSummary` persistence (see [docs/features/pagination-engine.md](docs/features/pagination-engine.md)).
- Hosting and configuration (DI composition root, options validation) and the `IScraperAdministration`/`IFixtureAdministration` surfaces.
- `samples/Sanare.Samples.Lenovo` implements only `detail --offline`, `list --offline`, and `validate` — its spec's `--live`, `capture`, and `approve` modes depend on acquisition wiring and the authoring workflow, neither of which exists yet for the sample.
- End-to-end OpenTelemetry/Aspire wiring. The observability primitives (activity source, metrics, cardinality guard, redaction, audit log, alerting) exist and the acquisition pipeline emits through them, but neither runner is instrumented yet.

### Recommended next step

Milestones M1–M3 are substantially in place: the offline vertical slice, governed HTTP acquisition with browsing identity, the browser tier with its real-Chromium integration suite, and pagination streaming through both runners. The recommended next increment is **M4 — authoring**: approve the [Agent Framework and OmniRoute integration](docs/features/agent-framework-integration.md) design, then build the agent toolset (row 13) followed by the authoring workflow (row 12) in the [feature index](docs/features/overview.md). Smaller independent follow-ups are driving the `LoadMoreButton` / `InfiniteScroll` strategies through the browser tier, instrumenting both runners against the existing observability primitives, and consulting the already-implemented redirect policy and `llms.txt` discovery from the governed acquirer. Open work is tracked in [GitHub issues](https://github.com/sommmen/Sanare/issues).
