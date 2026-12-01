# Acquisition Pipeline

> Feature spec for code-forge implementation planning.
> Source: extracted from docs/sanare/tech-design.md §8
> Created: 2026-09-06
> Implementation status: partial — `Sanare.Http.AcquisitionScrapeRunner` composes the controlled HTTP/fixture boundary, browsing identity, bounded consent retry, deterministic plan execution, and result provenance for live single-page runs. `AcquisitionPipelineFactory.CreateBrowser(...)` wires a `TieredContentAcquirer` that dispatches `AcquisitionTier.Browser` requests to `Sanare.Browser.BrowserContentAcquirer` with no fallback edge in either direction (see [browser-tier.md](browser-tier.md)). `StreamAsync` runs multi-page acquisition through `PaginationDriver` (see [pagination-engine.md](pagination-engine.md)). Redirect policy and `llms.txt` discovery are implemented but not yet consulted by `GovernedContentAcquirer`.

| Field | Value |
|-------|-------|
| Component | acquisition-pipeline |
| Priority | P0 |
| SRS Refs | — (no SRS; traces to tech-design §3.6 AC-008, AC-009, AC-010, AC-011, AC-012, AC-027, AC-032, AC-033) |
| Tech Design | §8.1 — row 6 "Acquisition Pipeline"; §7.4 (system limits); §7.6 (retry/circuit breaker); §8.4 (data flow); §11.3; §11.4 (DR-014 adaptive rate limiting + manual challenge hand-off) |
| Depends On | scrape-api-contracts, fixture-corpus |
| Blocks | browsing-identity, browser-tier, plan-runtime |

## Purpose

Everything that touches the network goes through one pipeline, so acquisition-mode policy, politeness, caching, robots.txt handling, rate limiting, circuit breaking, and fixture capture are enforced in exactly one place. `Compliance` is the default and enforces robots rules with a bot-identifying identity; audited `Stealth` configuration may enable supported mitigation capabilities for public data. Both modes retain the same per-host request-volume safeguards, and offline replay substitutes disk for sockets.

## Scope

**Included:**

- The `IContentAcquirer` abstraction and its HTTP implementation over `HttpClient`/`SocketsHttpHandler`.
- Per-host rate limiting (requests/minute with burst) and per-host concurrency limiting, shared across all
  runs in the process; optional per-source **adaptive (AIMD) rate mode** that climbs toward a configured
  ceiling on clean responses and halves immediately on any block signal (DR-014).
- Politeness delay with jitter between sequential requests to the same host.
- `robots.txt` fetching, parsing, and caching for every source (always on, needed for `llms.txt` discovery
  and crawl-delay information). `AcquisitionMode.Compliance` is the default and enforces applicable
  `Disallow` rules; explicitly configured, audited `AcquisitionMode.Stealth` records its robots decision.
  Crawl-delay is honoured as a politeness floor whenever robots.txt is readable in either mode.
- Discovery-document (`llms.txt`) acquisition when referenced by robots.txt, through the same governed path
  as any other target request — this fetch/parse is independent of whether `Disallow` enforcement is on.
- Conditional-request HTTP caching (`ETag`/`Last-Modified`) persisted under `cache/http/`.
- Retry with exponential back-off and full jitter for transient failures; `Retry-After` obedience.
- Circuit breaker per host on 403/challenge streaks, plus a distinct non-auto-closing `ChallengePaused`
  state for hard challenge/IP-block signatures, clearable only by a clean probe or an operator-invoked
  manual browser hand-off (DR-014) — never by automated bypass.
- Redirect handling with a bounded chain and cross-host policy.
- Response size ceiling and streaming abort.
- Content-type gating and charset detection.
- Fixture capture of every fetched response (delegated to `fixture-corpus`).
- Offline mode: resolve from fixtures, never open a socket.
- Cookie jar scoped per source (needed for consent walls), with cookies never persisted to fixtures.

**Excluded:**

- What headers to send and what identity to present — `browsing-identity` supplies the header set.
- Driving a real browser — `browser-tier` sits beside this component and reuses its limiter, robots, and
  capture services.
- Interpreting the response body — `plan-runtime`.
- Result caching of typed payloads — that is a higher layer keyed by plan commit.

## Core Responsibilities

1. **Fetch** a URL and return a normalised `AcquiredContent` (bytes, content type, charset, final URL,
   status, headers, origin).
2. **Pace** all traffic per host so the target never sees a burst the library would not want to receive.
3. **Honor** `Retry-After` and cache headers unconditionally; read robots.txt for crawl-delay and discovery
   hints in both modes, enforce its applicable `Disallow` rules in default `AcquisitionMode.Compliance`, and
   record the decision for explicitly configured, audited `AcquisitionMode.Stealth` sources (see §11.4/DR-016).
4. **Stop** rather than escalate when a host signals blocking.
5. **Capture** every response into the fixture corpus so the corpus grows naturally from real runs.
6. **Replay** from the corpus when offline, with a hard guarantee of no network I/O.

## Interfaces

### Inputs

- **`AcquisitionRequest`** (from `plan-runtime`, `pagination-engine`, `authoring-workflow`) — URL, source
  id, method, expected content types, page role, cancellation token.
- **`BrowsingIdentity` header set** (from `browsing-identity`).
- **`AcquisitionOptions`** (from `hosting-configuration`) — per-host limits, timeouts, robots policy,
  cache policy, offline flag, `AllowInsecureTransport`.

### Outputs

- **`AcquiredContent`** (to `plan-runtime`, `browser-tier`, `authoring-workflow`).
- **`CaptureRequest`** (to `fixture-corpus`).
- **Acquisition diagnostics and metrics** (to `observability`).

### Dependencies

- **`fixture-corpus`** — capture and offline replay.
- **`browsing-identity`** — header profile per request.
- **`System.Threading.RateLimiting`** — token-bucket and concurrency limiters.
- Retry and circuit breaking are implemented in-repo rather than on
  `Microsoft.Extensions.Http.Resilience`/Polly; see "Implementation Plan" → "Delivery decisions".

## Data Flow

```mermaid
flowchart TD
    A[AcquisitionRequest] --> B{offline mode?}
    B -- yes --> C[FixtureCorpus lookup]
    C -->|hit| D[AcquiredContent origin=Fixture]
    C -->|miss| E[SNR-FIX-001]
    B -- no --> F{Compliance mode AND robots disallows?}
    F -- yes --> G[SNR-ACQ-004 DisallowedByRobots]
    F -- no --> H{circuit open for host?}
    H -- yes --> I[SNR-ACQ-003 Blocked - fail fast]
    H -- no --> J[Per-host rate limiter + concurrency limiter]
    J --> K[Politeness delay with jitter]
    K --> L[HTTP cache: add If-None-Match / If-Modified-Since]
    L --> M[Send with identity headers]
    M --> N{status}
    N -- 304 --> O[Serve cached body, origin=Cache]
    N -- 2xx --> P[Stream with size ceiling]
    N -- 429 --> Q[Honour Retry-After, retry or SNR-ACQ-002]
    N -- 403/challenge --> R[Record streak, maybe open circuit, SNR-ACQ-003]
    N -- 5xx --> S[Retry with backoff+jitter]
    P --> T[Capture to FixtureCorpus]
    T --> D
```

## Key Behaviors

### Interface

```csharp
public interface IContentAcquirer
{
    ValueTask<AcquiredContent> AcquireAsync(
        AcquisitionRequest request, CancellationToken ct = default);
}

public sealed record AcquiredContent(
    Uri RequestedUrl, Uri FinalUrl, int StatusCode, string ContentType,
    Encoding Charset, ReadOnlyMemory<byte> Body,
    IReadOnlyDictionary<string, string> Headers,
    ContentOrigin Origin, string? FixtureId, TimeSpan Elapsed);

public enum ContentOrigin { Network, Cache, Fixture, Browser }
```

### Rate limiting and politeness

1. One `PartitionedRateLimiter<string>` partitioned by host, configured as a token bucket: 20 requests per
   minute with burst 5 by default (§7.4), overridable per host, and per-source `RateLimit.Mode` (DR-014):
   - `Fixed` (default off): the classic static token bucket described above, unchanged.
   - `Adaptive` (opt-in per source): an AIMD (additive-increase/multiplicative-decrease) controller wraps
     the same token bucket. Every clean response window (no `429`/`503`/`403`/challenge signature) grows the
     effective rate by a small additive step, up to a source-configured ceiling (e.g. up to 60 req/min for
     a permissive site, never above the configured `RateLimit.MaxRequestsPerMinute` ceiling). Any
     `429`/`503`/`403`/challenge signature halves the effective rate immediately (multiplicative decrease)
     and restarts the additive climb from there. The intent is the ceiling the user calibrated empirically —
     "1000/min gets blocked, 60/min never does" — reached automatically and conservatively rather than
     hard-coded per source.
   - The AIMD state (current effective rate, last adjustment reason/timestamp) is exposed on
     `sanare.acquisition.rate_limit_effective` (tag `host`, matching the limiter's own partition key and the
     shipped `ScraperMetrics.SetEffectiveRateLimit` signature) so operators can see the controller converge.
2. One `SemaphoreSlim`-backed concurrency limiter per host, default 2.
3. Both limiters are **process-wide singletons**, so two concurrent `RunAsync` calls against the same host
   share one budget (AC-027) — this is asserted directly, because it is the difference between polite and
   accidentally hostile.
4. Politeness delay: after each response, wait `max(configuredDelay, robotsCrawlDelay)` ± 20 % jitter
   before the next request to the same host. Jitter uses a seeded `Random` in tests for determinism. Under
   `Adaptive` mode this delay is derived from the current AIMD rate rather than the static configured value.
5. Requests queue rather than fail when a limit is reached; only the run wall-clock (30 min) or
   cancellation ends the wait.
6. Adaptive mode never raises the ceiling in response to a block signal — multiplicative decrease is
   one-directional per incident; it only ever makes the pipeline more conservative in reaction to pushback,
   never more aggressive (this is the AIMD half that keeps the design's "polite by default" posture intact).

### robots.txt

- Fetched once per host and cached in memory for 24 hours and on disk under `cache/http/robots/`, regardless of mode, because crawl-delay and `llms.txt` discovery depend on it.
- Parsed for `User-agent`, `Disallow`, `Allow` (longest-match wins), `Crawl-delay`, and `Sitemap`, matching the configured identity token first and falling back to `*`.
- An unreachable robots file is logged and treated as no restrictions after the short retry budget; a `404` means no restrictions. This does not relax any other traffic controls.
- **`AcquisitionMode.Compliance` (default):** an applicable `Disallow` fails with `SNR-ACQ-004` before a socket is opened. Its identity identifies Sanare as an automated client.
- **`AcquisitionMode.Stealth`:** an applicable `Disallow` may proceed only through the normal governed path and is emitted as a mode/robots diagnostic. `Crawl-delay` remains a politeness floor. This mode does not permit login, paywall, authentication, authorization, or access-control bypass.

### Discovery documents (`llms.txt`)

- After a successful `robots.txt` fetch, the parser looks for a valid discovery-document reference (a
  `Sitemap`-style line or documented `llms.txt` convention). When one resolves to a same-host, `https://`
  URL, it is fetched through the normal `IContentAcquirer` path — same identity, limiter, cache, retry,
  circuit breaker, and redaction as any other request. There is no separate network path.
- The response is capped at 512 KiB while streaming; exceeding the cap aborts the read and fails
  `SNR-ACQ-010` without buffering the full body.
- Any failure to resolve, fetch, or parse the discovery document — absent reference, timeout, non-2xx,
  disallowed by its own robots check, wrong content type, or over the size cap — fails with
  `SNR-ACQ-009` and is treated as **non-fatal**: the caller (authoring workflow) proceeds without discovery
  evidence. This request never triggers a retry escalation, a circuit-breaker trip shared with page
  content, or a browser-tier fallback.
- A successful fetch is always offered to the fixture corpus with page role `discovery-llms`, redacted
  exactly like any other captured response, so offline replay and regression fixtures can include it.
- Discovery-document fetches are cached the same way as any other GET (`ETag`/`Last-Modified`, header-driven
  TTL) so repeated authoring/healing runs for the same source do not re-fetch it needlessly.

### Retry and circuit breaking

| Condition | Behaviour |
|-----------|-----------|
| `408`, `425`, `429`, `500`, `502`, `503`, `504`, socket/timeout | Retry up to 3 times, exponential base 500 ms, full jitter, cap 30 s |
| `429`/`503` with `Retry-After` | Wait exactly the indicated delay (seconds or HTTP-date), capped at 120 s; exceeding the cap fails `SNR-ACQ-002` immediately rather than sleeping |
| `403` or a challenge-page signature | No retry; increment the host's block streak |
| 5 consecutive 403/challenge within 5 min | Open the circuit for 30 min; subsequent requests fail fast with `SNR-ACQ-003` without touching the network |
| Circuit reopens on a **hard** challenge signature (Cloudflare-style interstitial, IP-block page) rather than a generic 403 streak | Open the circuit indefinitely (no 30-min auto-close) and enter `ChallengePaused` (`SNR-ACQ-011`, DR-014); automated retries stop for that source until an operator acts |
| `404`/`410` | No retry; returned to the caller so a plan's `notFound` predicate can classify it |

Challenge detection is signature-based (known interstitial markers in a small body, or a `cf-mitigated`
style header); it never attempts to solve anything (DR-006). When the circuit opens on a generic 403 streak,
the run returns `Blocked` and auto-closes after the cool-down; escalation to the browser tier as a blocking
workaround is explicitly not performed.

When the circuit instead opens on a **hard** challenge/IP-block signature, the pipeline moves the source to
`ChallengePaused` rather than a time-boxed `Blocked`. There are exactly two ways out, both consistent with
DR-006/NG-1–NG-3 (never automate around a block):

1. **Cool-down and retry** — the breaker still re-probes at a slow, widening interval (never faster than the
   30-min baseline) and self-clears if a probe succeeds cleanly.
2. **Manual challenge hand-off** — an operator, in a development or investigation context, explicitly
   invokes `IChallengeHandoff.OpenAsync(sourceId)`, which launches a real, visible browser (the same
   `browser-tier` browser binary, not a stealth/automation-evasion build) against the source's URL, under
   the operator's own network path and interactively-supplied credentials/cookies where relevant. The
   operator manually satisfies the page (e.g. by simply browsing normally until the site's own risk
   scoring resets). Nothing about this path solves a CAPTCHA programmatically, spoofs a fingerprint, or
   forges identity — it is a human doing what a human is allowed to do, then telling the pipeline "the block
   is likely cleared, please re-probe." On completion the pipeline runs one supervised probe request and, if
   clean, closes the circuit and logs `ManualChallengeHandoffResolved`; a repeated 403/challenge keeps
   `ChallengePaused` open. `IChallengeHandoff` has no automated caller anywhere in the codebase — it is
   reachable only from an explicit CLI/API action gated the same way as other operator-only surfaces
   (§11.2 authorization matrix), and is disabled entirely in `ExecutionMode.OfflineFixture`/CI profiles.

### Caching

- Conditional requests are issued whenever a cached entry has an `ETag` or `Last-Modified`.
- Freshness honours `Cache-Control`/`Expires` with a floor of 5 minutes and a ceiling of 7 days (§7.4).
- `no-store` responses are never written to the HTTP cache (but may still be captured as a fixture, since
  fixtures serve a different, explicitly-recorded purpose).
- Cache entries store body + a header subset with `Set-Cookie` removed.
- Storage is a two-level hash-prefixed directory (`cache/http/ab/cd/{key}`) per §10.3.

### Safety limits

- Response body ceiling 16 MiB, enforced while streaming; exceeding it aborts the read and fails
  `SNR-ACQ-007` without buffering the whole payload.
- Redirect chain ≤ 10; exceeding fails `SNR-ACQ-008`. Cross-host redirects are followed but re-checked
  against robots and the destination host's limiter.
- `AllowInsecureTransport = false` by default: an `http://` target or a redirect to `http://` fails; TLS
  validation is never disabled.
- Unexpected content type (e.g. `application/pdf` when markup was expected) fails `SNR-ACQ-006` rather
  than being parsed as HTML.
- Charset detection order: `Content-Type` charset → BOM → `<meta charset>` → UTF-8 fallback with a
  warning diagnostic.
- Discovery-document body ceiling 512 KiB, enforced while streaming; exceeding it aborts the read and fails
  `SNR-ACQ-010` without buffering the whole payload, and never blocks the caller's page-content acquisition.

## Constraints

- **Single choke point** — no component other than `browser-tier` may create an `HttpClient` for target
  traffic; asserted by an architecture test.
- **Limiters are shared and process-wide** — per-host budgets are not per-run.
- **Offline mode opens no sockets** — asserted with a connect-throwing handler.
- **Never increase traffic around a block** — a blocked host yields `Blocked`; an explicitly preconfigured Stealth profile may be used only on a later governed run, never as an automatic response.
- **Stealth capabilities are explicit and provider-backed** (DR-006); optional proxy rotation and validated TLS/JA3 or UA/fingerprint profiles are configured before a run, never selected in response to a block.
- Every response, including error responses that carry a body, is offered to the fixture corpus so that
  consent walls and empty results become testable artefacts.
- **Adaptive rate limiting only ever tightens automatically** — the additive-increase step is the sole
  automated way the ceiling moves up; a block signal always moves it down immediately (DR-014).
- **The manual challenge hand-off is not an automated pipeline branch** — `IChallengeHandoff` has zero
  in-pipeline callers; it is reachable only through an explicit operator action, disabled in offline/CI
  profiles, and never solves a challenge programmatically (DR-006, DR-014, mirrors `browser-tier` DR-004).

## Acceptance Criteria

| AC-ID | Priority | Criterion | Expected Result | Verification Method |
|-------|----------|-----------|-----------------|---------------------|
| AC-008 | P0 | Given a per-host limit of 20/min and 60 queued requests | Requests are paced; none are dropped; the observed rate never exceeds 20/min in any sliding minute | Integration — scripted handler with a request-timestamp log; assert windowed counts |
| AC-009 | P0 | Given a `429` with `Retry-After: 5` | The next attempt occurs no earlier than 5 s later; exactly one retry is issued | Integration — fake clock + stub server |
| AC-009b | P0 | Given a `429` with `Retry-After: 600` (over the 120 s cap) | Fails immediately with `SNR-ACQ-002`; no sleep occurs | Unit — cap boundary |
| AC-010 | P0 | Given 5 consecutive `403` responses within 5 minutes | The circuit opens; the 6th request fails with `SNR-ACQ-003` **without** a network call; it closes after 30 min | Integration — assert stub server receives exactly 5 requests |
| AC-010b | P0 | Given 4 consecutive `403` then a `200` | The circuit stays closed and the streak resets | Integration — boundary below the threshold |
| AC-011 | P0 | Given `robots.txt` disallows the path in default `AcquisitionMode.Compliance` | Fails with `SNR-ACQ-004`; the stub server records zero requests for that path | Integration — robots enforcement |
| AC-011a | P0 | Given robots.txt disallows the path in explicit `AcquisitionMode.Stealth` | The request proceeds through the normal governed path with a mode/robots audit record; rate limiting, circuit breaker, and `Retry-After` still apply | Integration — explicit-stealth conformance |
| AC-011b | P0 | Given `robots.txt` returns 404 | The request proceeds (no restrictions) in either acquisition mode | Integration — standard-conformance |
| AC-012 | P0 | Given offline mode | Content resolves from the fixture corpus and no socket is opened | Integration — connect-throwing handler |
| AC-027 | P1 | Given two concurrent runs against the same host | They share one per-host limiter; combined rate respects the single budget | Integration — two parallel runners, one stub host |
| AC-ACQ-001 | P0 | Given a `Crawl-delay: 10` in robots.txt and a configured delay of 2 s | The larger (10 s) is used | Unit — delay selection |
| AC-ACQ-002 | P0 | Given a cached entry with an `ETag` and a `304` response | The cached body is returned with `Origin = Cache`; no body is transferred | Integration — conditional request |
| AC-ACQ-003 | P0 | Given a response with `Cache-Control: no-store` | Nothing is written to `cache/http/`; a fixture may still be captured | Unit — cache-policy negative |
| AC-ACQ-004 | P0 | Given a response whose body exceeds 16 MiB | The read aborts with `SNR-ACQ-007`; peak memory stays bounded well below the body size | Integration — streaming abort with a 32 MiB stub response |
| AC-ACQ-005 | P0 | Given a body of exactly 16 MiB | It is accepted | Integration — the exact boundary |
| AC-ACQ-006 | P0 | Given a redirect chain of 11 hops | Fails with `SNR-ACQ-008`; 10 hops succeeds | Integration — both boundaries |
| AC-ACQ-007 | P0 | Given an `http://` target with `AllowInsecureTransport = false` | Fails before connecting | Unit — transport policy |
| AC-ACQ-008 | P0 | Given a `200` with `Content-Type: application/pdf` when markup was expected | Fails with `SNR-ACQ-006`; the body is not parsed | Unit — content-type gate |
| AC-ACQ-009 | P0 | Given a `503` then a `200` | One retry occurs with back-off; the caller sees success | Integration — transient retry |
| AC-ACQ-010 | P0 | Given a `403` | No retry is attempted | Integration — assert exactly one request |
| AC-ACQ-011 | P0 | Given cancellation during the politeness delay | The operation cancels promptly (< 100 ms) with `OperationCanceledException`, and the limiter lease is released | Unit — cancellation |
| AC-ACQ-012 | P0 | Given any successful fetch | A capture is offered to the fixture corpus with the correct source id, page role, and tier | Unit — capture invocation with a fake corpus |
| AC-ACQ-013 | P1 | Given a page declaring `charset=ISO-8859-1` with accented Dutch text | Text decodes correctly; no mojibake | Unit — charset detection |
| AC-ACQ-014 | P1 | Given a page with no charset anywhere | UTF-8 is used and a warning diagnostic is recorded | Unit — fallback path |
| AC-ACQ-015 | P1 | Given robots.txt is unreachable 3 times | Requests proceed with a warning; the failure is recorded in the compliance report | Integration — fail-open grace |
| AC-ACQ-016 | P1 | Given a cross-host redirect | Destination-host robots (including Compliance-mode `Disallow` enforcement), crawl-delay, and limiters are applied | Integration — two stub hosts |
| AC-ACQ-017 | P1 | Given `robots.txt` validly references an `llms.txt` document | It is fetched through the normal `IContentAcquirer` path (same identity, limiter, cache, retries) and captured as a `discovery-llms` fixture | Integration — stub robots + `llms.txt` responses; assert identical governance and fixture capture |
| AC-ACQ-018 | P1 | Given the discovery-document fetch fails, is disallowed, is malformed, or is absent | Fails with `SNR-ACQ-009` as a non-fatal diagnostic; the caller's primary page-content acquisition proceeds unaffected and no browser-tier fallback is triggered | Integration — each failure mode; assert page acquisition still succeeds |
| AC-ACQ-019 | P1 | Given a discovery-document response exceeding 512 KiB | The read aborts and fails `SNR-ACQ-010` without buffering the full body | Integration — streaming abort with an oversized stub response |
| AC-ACQ-020 | P1 | Given `RateLimit.Mode = Adaptive` and a sustained run of clean `200` responses | The effective rate climbs additively toward, but never above, the configured ceiling | Integration — fake clock; assert monotonic non-decreasing rate bounded by the ceiling |
| AC-ACQ-021 | P1 | Given `RateLimit.Mode = Adaptive` and a `429`/`403`/challenge signature mid-run | The effective rate is immediately halved and the additive climb restarts from the reduced value; the rate never increases as a reaction to a block signal | Integration — inject a block response mid-run; assert rate trajectory |
| AC-033 | P1 | Given 5 consecutive hard challenge/IP-block signatures (not a generic 403 streak) | The circuit opens as `ChallengePaused` (`SNR-ACQ-011`) with no auto-close timer; subsequent requests fail fast without a network call until either a successful slow-interval probe or an operator-invoked manual hand-off clears it; no automated CAPTCHA solving or access-control bypass occurs; identity/proxy capabilities remain fixed for the run | Integration — assert no requests during pause window; assert clearance paths |
| AC-ACQ-022 | P1 | Given a source in `ChallengePaused` and an operator invokes `IChallengeHandoff.OpenAsync` followed by one clean probe | The circuit closes, `ManualChallengeHandoffResolved` is logged, and normal acquisition resumes | Integration — fake handoff completion + stub clean probe |
| AC-ACQ-023 | P0 | Given `ExecutionMode.OfflineFixture` or a CI profile | `IChallengeHandoff.OpenAsync` throws immediately without attempting to launch a browser | Unit — mode gate |

## Error Handling

| Code | Raised when | Severity | Status | Retryable |
|------|-------------|----------|--------|-----------|
| `SNR-ACQ-001` | Transport failure after retries | Error | `ExtractionFailed` | Yes |
| `SNR-ACQ-002` | Rate limited beyond the wait cap | Error | `RateLimited` | Yes, later |
| `SNR-ACQ-003` | Blocked / circuit open | Error | `Blocked` | No (until the circuit closes) |
| `SNR-ACQ-004` | robots.txt disallows in `AcquisitionMode.Compliance` (the default) | Error | `DisallowedByRobots` | No |
| `SNR-ACQ-005` | Consent wall detected and unhandled | Error | `ConsentWallBlocked` | No |
| `SNR-ACQ-006` | Unsupported content type | Error | `ExtractionFailed` | No |
| `SNR-ACQ-007` | Response body exceeds the ceiling | Error | `ExtractionFailed` | No |
| `SNR-ACQ-008` | Redirect chain too long | Error | `ExtractionFailed` | No |
| `SNR-ACQ-009` | Discovery document unavailable, malformed, disallowed, or unresolved | Warning | n/a — non-fatal, caller proceeds | No |
| `SNR-ACQ-010` | Discovery document body exceeds 512 KiB | Warning | n/a — non-fatal, caller proceeds | No |
| `SNR-ACQ-011` | Hard challenge/IP-block signature circuit opens (DR-014) | Error | `ChallengePaused` | No (until a clean probe or manual hand-off clears it) |
| `SNR-ACQ-012` | Request method is not `GET` | Error | `InvalidRequest` | No |
| `SNR-ACQ-013` | A redirect hop lands on an insecure `http://` URL | Error | `ExtractionFailed` | No |
| `SNR-ACQ-014` | No charset was declared anywhere and UTF-8 was assumed | Warning | n/a — non-fatal, decoding proceeds | No |

A non-`https` *target* URL is rejected as `SNR-API-001` (`InvalidUrl`), whose catalog entry already covers
unsupported schemes; `SNR-ACQ-013` covers only the mid-chain redirect case, which is a transport-policy
violation rather than a malformed request.

Every acquisition diagnostic carries the host, the final URL, the status code, the attempt number, and the
origin, so a failed run explains itself without a debugger. `SNR-ACQ-009`/`SNR-ACQ-010` are logged at
warning severity rather than error because they never fail the caller's primary acquisition. `SNR-ACQ-011`
is distinct from `SNR-ACQ-003` (`Blocked`): `Blocked` is a short, self-clearing 403 streak; `ChallengePaused`
is a hard challenge/IP-block signature that does not auto-close and requires a clean probe or an
operator-invoked manual hand-off (DR-014) to resolve.

## File Structure

The acquisition *contracts* live in `Sanare.Core` so that `RequestIdentity` stays below `Sanare.Http` and
the assembly reference remains one-directional (`Sanare.Http → Sanare.Core`); the *governed machinery*
lives in `Sanare.Http` beside the identity and compliance boundary it consults on every request. See
"Implementation Plan" → "Delivery decisions" for the reasoning.

```
src/
├── Sanare.Core/
│   └── Acquisition/
│       ├── IContentAcquirer.cs          # contract
│       ├── HttpContentAcquirer.cs       # transport only: guards, send, bounded read, capture, replay
│       ├── AcquisitionModels.cs         # AcquisitionRequest, AcquiredContent, ContentOrigin,
│       │                                # RequestIdentity, AcquisitionOptions, AcquisitionException
│       ├── AcquisitionPolicyOptions.cs  # RateLimitOptions, RobotsOptions, RetryOptions,
│       │                                # BreakerOptions, CacheOptions, AcquisitionPolicyOverride
│       └── Content/
│           ├── CharsetDetector.cs       # in Core, not Http: the transport that consumes these
│           ├── ContentTypeGate.cs       # lives here, and Sanare.Http → Sanare.Core is one-directional
│           └── BoundedStreamReader.cs
└── Sanare.Http/
    ├── GovernedContentAcquirer.cs       # IContentAcquirer decorator assembling everything below
    ├── AcquisitionPipelineFactory.cs    # composition root: one clock and one limiter registry for all
    ├── Politeness/
    │   ├── IHostLimiterRegistry.cs
    │   ├── HostLimiterRegistry.cs
    │   ├── PolitenessDelay.cs
    │   ├── HostBudget.cs
    │   └── AdaptiveRateController.cs
    ├── Robots/
    │   ├── IRobotsPolicy.cs             # also declares RobotsDecision
    │   ├── RobotsPolicy.cs
    │   ├── RobotsTxtParser.cs
    │   └── RobotsRuleSet.cs             # also declares RobotsRule
    ├── Discovery/
    │   └── DiscoveryDocumentResolver.cs # also declares DiscoveryDocument; no interface, as nothing
    │                                    # substitutes it and it already composes IContentAcquirer
    ├── Resilience/
    │   ├── AcquisitionResiliencePipeline.cs  # also declares RetryDisposition, RetryDecision
    │   ├── RetryAfterPolicy.cs
    │   ├── BlockCircuitBreaker.cs       # also declares BreakerState
    │   ├── ChallengeDetector.cs         # also declares ChallengeSeverity
    │   └── IChallengeHandoff.cs         # also declares ExecutionMode, ChallengeHandoffResult
    ├── Caching/
    │   ├── IHttpResponseCache.cs        # also declares CachedResponse
    │   ├── FileHttpResponseCache.cs
    │   └── CachePolicy.cs
    └── Redirects/
        └── RedirectPolicy.cs            # also declares RedirectHop
```

> As built, `Content/` sits under `Sanare.Core/Acquisition/` rather than under `Sanare.Http/`. Its only
> consumer is `HttpContentAcquirer`, which lives in `Sanare.Core`; placing the helpers in `Sanare.Http`
> would have inverted the one-directional assembly reference this section opens by stating.

## Test Module

**Test file**: `tests/Sanare.Http.Tests/Acquisition/GovernedContentAcquirerTests.cs`

> As built, the governed pipeline's tests live under `tests/Sanare.Http.Tests/Acquisition/` and the Core
> transport keeps its own suite at `tests/Sanare.Core.Tests/Acquisition/`. The single-file Test Module this
> section originally proposed was split along the same seam as the production code, for the same reason.

**Test scope**:

- **Unit**: `RobotsTxtParser` (longest-match, wildcards, crawl-delay, malformed input); `RetryAfterPolicy`
  seconds and HTTP-date forms plus the 120 s cap; `BlockCircuitBreaker` streak/threshold/reset windows
  with a fake clock, including the `ChallengePaused` (no auto-close) branch; `CharsetDetector` precedence;
  `ContentTypeGate`; `BoundedStreamReader` at the exact ceiling; `HostLimiterRegistry` partition identity
  (same host ⇒ same limiter instance); `AdaptiveRateController` additive-increase/multiplicative-decrease
  trajectory and ceiling clamp. `IChallengeHandoff` is implemented by the browser tier and has focused
  mode-gate and integration coverage. `AcquisitionArchitectureTests` separately asserts that it has no
  automated pipeline call sites. See "Deviations recorded during implementation".
- **Integration**: an in-process scripted `HttpMessageHandler` (`ScriptedHandler`) drives
  `GovernedContentAcquirer` end to end through the robots gate (disallow, allow, missing `robots.txt`,
  stealth-mode override), the no-retry rule for `403`, corpus recording of error bodies, and the shared-limiter
  guarantee behind AC-027 — a `Crawl-delay` one acquirer learns binds every acquirer over the same
  `HostLimiterRegistry`. `Offline_mode_opens_no_socket` proves the offline path with a connect-throwing
  handler. `DiscoveryDocumentResolverTests` resolves a stub `robots.txt`/`llms.txt` pair across success,
  absence, transport failure, and disallow.

  > Pacing windows, `Retry-After`, the `403` streak breaker, challenge signatures, redirect classification,
  > conditional requests, and body-size ceilings are verified at the **unit** level against their owning types
  > rather than through the scripted handler. The integration clock is a frozen `FakeTimeProvider`, so any
  > non-zero politeness delay would park an integration test forever; time-dependent behaviour is therefore
  > asserted where the clock can be driven directly. Discovery-document oversize is likewise a unit assertion
  > (`SNR-ACQ-010` via `BoundedStreamReader`).

- **Fixtures / Mocks**: scripted-handler responses and `robots.txt`/`llms.txt` bodies are declared inline
  in each test rather than as files on disk, so a body and the assertion about it stay readable together;
  the existing `tests/Sanare.Http.Tests/Data/` HTML files remain the identity suite's, not this one's. A
  local `FakeTimeProvider` backs every delay and window assertion so no test sleeps in real time, and a
  `RecordingFixtureCorpus` asserts capture calls. Both live in `AcquisitionTestHarness.cs`.

As-built test files, all under `tests/Sanare.Http.Tests/Acquisition/`:

| File | Covers |
|---|---|
| `AcquisitionTestHarness.cs` | `FakeTimeProvider`, `ScriptedHandler`, `RecordingFixtureCorpus` — no tests of its own |
| `GovernedContentAcquirerTests.cs` | End-to-end composition: gate order, cache bypass, capture, error codes |
| `PolitenessTests.cs` | `HostLimiterRegistry` partition identity, `HostBudget` floor, `PolitenessDelay` jitter bounds, `AdaptiveRateController` AIMD, `RetryAfterPolicy` both wire forms and the cap |
| `RobotsTests.cs` | `RobotsTxtParser` longest-match, wildcards, `Crawl-delay`, malformed input; `RobotsPolicy` decisions |
| `AcquisitionResiliencePipelineTests.cs` | Retry classification, full-jitter backoff growth and ceiling |
| `BlockCircuitBreakerTests.cs` | Streak/threshold/reset windows and the `ChallengePaused` no-auto-close branch |
| `HttpResponseCacheTests.cs` | Store/read round-trip, freshness, revalidation, key derivation |
| `RedirectPolicyTests.cs` | Hop ceiling, cross-host detection, scheme downgrade |
| `DiscoveryDocumentResolverTests.cs` | `llms.txt` success, absence, oversize, and robots-disallow |
| `AcquisitionArchitectureTests.cs` | Layering guards (see "Constraints") |

`tests/Sanare.Core.Tests/Acquisition/` keeps `HttpContentAcquirerTests.cs` (transport guards, bounded read,
capture, replay) and `ContentHelperTests.cs` (`CharsetDetector` precedence, `ContentTypeGate`,
`BoundedStreamReader` at the exact ceiling).

## Implementation Plan

> Planned: 2026-09-13. Milestone M2 (with `browsing-identity`). This section is the build order for this
> component; it does not restate the behaviour above, only how to land it.

### Preconditions

Seven things this spec assumes are already true are not true yet. Each is a decision that must be made
before the first line of governed-pipeline code, not discovered mid-build.

1. **`AcquisitionOptions` has no policy surface.** `Sanare.Core.Acquisition.AcquisitionOptions` is
   `(bool Offline, bool AllowInsecureTransport, long MaximumResponseBytes)` — three members. Every knob this
   spec names (per-host rate, burst, concurrency, politeness delay, jitter, robots policy, retry budget,
   breaker thresholds, cache freshness bounds, redirect limit, discovery ceiling) has nowhere to live. T2
   adds the policy model.
2. **`HttpContentAcquirer` is a transport, not a pipeline.** It implements the GET-only guard, the
   HTTPS-by-default guard, offline replay, one `SendAsync`, identity application, the 16 MiB bounded read,
   the content-type gate, charset resolution, and fixture capture. There is no limiter, no robots lookup,
   no cache, no retry, no breaker, and no telemetry. Everything from §"Rate limiting and politeness"
   onward is greenfield.
3. **`ScrapeStatus` has no `ChallengePaused` member, and the enum is API-frozen.** `SNR-ACQ-011`,
   AC-033 and AC-ACQ-022 all require it. `Sanare.Abstractions` is guarded by a PublicApiGenerator approval
   test (`tests/Sanare.Abstractions.Tests/ApprovedApi/`), so appending the member is a deliberate,
   approved surface change rather than an incidental edit. T1 does it.
4. **`SNR-ACQ-001` and `SNR-ACQ-009` are each assigned twice.** This spec's Error Handling table says
   `-001` is "transport failure after retries" and `-009` is "discovery document unavailable"; the shipped
   `HttpContentAcquirer` raises `-001` for a non-`GET` method and `-009` for insecure transport, and
   `AcquisitionScrapeRunner.MapAcquisitionStatus` maps `-009` to `InvalidRequest`. Both documented meanings
   are needed by this component, so the code's two squatters must move. The same switch also maps
   `SNR-ACQ-006` to `PlanInvalid` where the table above says `ExtractionFailed`, and lets `-001` fall
   through to the `ExtractionFailed` default. T1 resolves all three.
5. **There is no home for per-source `RateLimit` configuration.** `AcquisitionSpec` (the plan-side request
   shape) has `Method`, `UrlTemplate`, `Headers`, `WaitFor`, `Interactions` and an explicit remark that
   issuing the request is this component's scope. DR-014's `RateLimit.Mode` / `RateLimit.MaxRequestsPerMinute`
   are not on it and must not be added to it — see the delivery decision below.
6. **The spec's File Structure block predates the assembly split.** It places `IContentAcquirer`,
   `AcquisitionRequest`, `AcquiredContent`, `ContentOrigin` and `AcquisitionOptions` under
   `src/Sanare.Http/`; they live in `src/Sanare.Core/Acquisition/` because `RequestIdentity` must sit below
   `Sanare.Http` to keep the reference one-directional (`Sanare.Http → Sanare.Core`), and because
   `FixtureScrapeRunner` and `pagination-engine`'s planned `ContentAcquirerPageSource` both consume the
   Core types. `browsing-identity`'s plan deferred this explicitly; this plan closes it.
7. **`Sanare.Http.Tests` cannot run an integration test yet.** It references only
   `Microsoft.NET.Test.Sdk`, `xunit`, `xunit.runner.visualstudio` and `PublicApiGenerator`. There is no
   `FakeTimeProvider` in this project (two unrelated
   copies exist under `Sanare.Core.Tests`), and the existing acquirer tests live at
   `tests/Sanare.Core.Tests/Acquisition/HttpContentAcquirerTests.cs`, not where this spec's Test Module
   says. T14 builds the harness.

### Delivery decisions

| Decision | Choice | Rationale |
|---|---|---|
| Assembly split | Contract types (`IContentAcquirer`, `AcquisitionRequest`, `AcquiredContent`, `ContentOrigin`, `RequestIdentity`, `AcquisitionOptions`, `AcquisitionException`) **stay** in `src/Sanare.Core/Acquisition/`; all new governed machinery (`Politeness/`, `Robots/`, `Discovery/`, `Resilience/`, `Caching/`, `Content/`) lands in `src/Sanare.Http/` | The File Structure block above predates the split. Moving the contracts up would force `Sanare.Core` to reference `Sanare.Http` for `FixtureScrapeRunner` and the pagination page source, inverting the one-directional reference. The machinery has no such pull and belongs next to identity/compliance, which it consults on every request. |
| Where the pipeline is assembled | A new `Sanare.Http.GovernedContentAcquirer` decorator implementing `IContentAcquirer` and wrapping the Core `HttpContentAcquirer`; `HttpContentAcquirer` keeps only transport concerns | Keeps the single choke point (callers still depend on one interface), keeps the Core transport testable without a limiter, and means the governed layer can consult `IBrowsingIdentityProvider`/`ComplianceReporter` — types that only exist in `Sanare.Http`. |
| `SNR-ACQ-001` collision | Return `-001` to "transport failure after retries". The non-`GET` guard moves to a new catalog code **`SNR-ACQ-012 UnsupportedRequestMethod`** (status `InvalidRequest`, non-retryable) | The catalog meaning is load-bearing for AC-009 and for `ScrapeStatus.Timeout`'s existing `["SNR-ACQ-001"]` mapping. A rejected method is a caller/plan defect, not a transport failure, and deserves its own code rather than borrowing one. |
| `SNR-ACQ-009` collision | Return `-009` to "discovery document unavailable" (Warning, non-fatal). A request-time non-`https` target URL raises the existing **`SNR-API-001 InvalidUrl`**, whose catalog text already covers "unsupported-scheme" and whose status is `InvalidRequest`; a redirect that lands on `http://` mid-chain raises a new **`SNR-ACQ-013 InsecureRedirect`** (status `ExtractionFailed`) | `-009` must be non-fatal, and the current insecure-transport use is fatal — they cannot share a code. `SNR-API-001` preserves today's observable `InvalidRequest` status without inventing a code, and the redirect case is a transport-policy violation that sits naturally beside `SNR-ACQ-008`. |
| `ScrapeStatus.ChallengePaused` | Append to the enum (additive-only, as documented), regenerate `Sanare.Abstractions.approved.txt`, and add `ChallengePaused => ["SNR-ACQ-011"]` to `ScrapeStatusCodes.For` | The enum is explicitly "closed, additive-only; new values only ever appended". `ScrapeStatusCodes` throws `ArgumentOutOfRangeException` on unmapped members, so the mapping is not optional. |
| Per-source `RateLimit` home | `AcquisitionOptions.RateLimit` (global defaults) plus an `AcquisitionOptions.SourceOverrides` / `HostOverrides` dictionary — **not** `AcquisitionSpec` | Extraction plans are git-committed, credential-free, authored artefacts; how fast an operator is willing to hit a host is deployment configuration, not plan vocabulary. Mirrors `IdentityOptions.SourceOverrides`, which already solved the same problem. |
| Retry/back-off constants | This spec's numbers win: ≤3 retries, exponential base 500 ms, full jitter, cap 30 s, `Retry-After` honoured exactly up to a 120 s cap | Tech-design §7.4's block gives `Base 2 s / Max 5 min / Retry-After ≤ 1 h`. Those are the *outer* run-level figures; a per-request retry that can sleep five minutes cannot coexist with the 30-minute run wall-clock. Recorded here as a known delta to reconcile in `tech-design.md` when §7.4 is next revised. |
| Politeness constants | `max(configuredDelay, robotsCrawlDelay)` with ±20 % jitter (this spec), defaulting `configuredDelay` to tech-design's 1500 ms `minHostDelay` | Reconciles both documents without changing either's intent: the formula is this spec's, the default value is §7.4's. |
| `sanare.acquisition.rate_limit_effective` tag | `host` | `ScraperMetrics.SetEffectiveRateLimit(double, string host)` already ships with `TagNames.Host`, tech-design's metric table agrees, and the limiter is partitioned by host. The `source` wording in §"Rate limiting and politeness" above is the outlier; correct the prose, not the code. |
| Resilience implementation | Hand-rolled `AcquisitionResiliencePipeline` over `System.Threading.RateLimiting`; **no** Polly / `Microsoft.Extensions.Http.Resilience` package | `src/` currently carries zero third-party `PackageReference`s and `Sanare.Abstractions` asserts that in a test. The required policy set is small and unusual (a breaker with two open states, one of which never auto-closes), so a policy library would be configured around more than it saves. The Dependencies list above is revised accordingly. |
| Robots cache location | In-memory 24 h + disk under the fixture-corpus root at `cache/http/robots/{host}.txt`; no new configuration root | The corpus root is the one path the library already owns and already writes to. |
| Test harness | ~~Add **WireMock.Net** as a test-only `PackageReference`~~ — **superseded, see below.** A scripted `HttpMessageHandler` plus a local `FakeTimeProvider` in `Sanare.Http.Tests` | `browsing-identity`'s plan deferred WireMock to "the wider acquisition integration harness"; this is that harness. A third `FakeTimeProvider` copy is cheaper than making `Sanare.Core.Tests` a referenced library. |
| Test relocation | New tests land in `tests/Sanare.Http.Tests/` per the Test Module above; the existing `tests/Sanare.Core.Tests/Acquisition/HttpContentAcquirerTests.cs` **stays** and keeps covering the Core transport | The two layers are now two types. Moving the transport tests away from the transport would leave `Sanare.Core` untested for guards it still owns. |

### Deviations recorded during implementation

**WireMock.Net was not adopted.** The decision above and T14 both call for it; the delivered suites use a
scripted `HttpMessageHandler` (`ScriptedHandler` in `tests/Sanare.Http.Tests/Acquisition/AcquisitionTestHarness.cs`)
instead. The pattern already existed in `tests/Sanare.Core.Tests/Acquisition/HttpContentAcquirerTests.cs`, it
adds no `PackageReference`, and it binds no ports — a real stub server would make the suite contend for a
port in CI to test a handler that never leaves the process. The acceptance criteria that name a WireMock
server (AC-008, AC-009) are satisfied by the same assertions against the scripted handler's request log.

**`RedirectPolicy` is implemented and unit-tested but not yet wired.** `GovernedContentAcquirer` does not
consult it; the Core transport still lets `HttpClientHandler` follow redirects and validates only the final
URL's scheme. Consequently the per-hop request counter and the cross-host robots re-check described under
"Key Behaviors" do not run yet, and `SNR-ACQ-008` / `SNR-ACQ-013` are raised only by direct callers of
`RedirectPolicy`. Wiring the explicit hop walk into the governed acquirer is the outstanding gap.

**`DiscoveryDocumentResolver` is caller-invoked only.** It is complete and tested but no runner calls it, so
`llms.txt` evidence does not yet reach the authoring loop.

**`IChallengeHandoff` has no implementation, by design.** Hand-off belongs to the browser tier; an
architecture test asserts that no production type implements or consumes it until that tier lands.

### Task order

**T1 — Error-code and status reconciliation.** Append `ChallengePaused` to `Sanare.Abstractions.ScrapeStatus`,
add `ScrapeStatus.ChallengePaused => ["SNR-ACQ-011"]` to `ScrapeStatusCodes.For`, and regenerate
`tests/Sanare.Abstractions.Tests/ApprovedApi/Sanare.Abstractions.approved.txt`. Re-point
`HttpContentAcquirer`'s two squatting codes: non-`GET` → `SNR-ACQ-012`, request-time non-`https` →
`SNR-API-001`. Rewrite `AcquisitionScrapeRunner.MapAcquisitionStatus` to match the Error Handling table
exactly: `SNR-ACQ-012`/`SNR-API-001` → `InvalidRequest` (preserving today's observable behaviour),
`SNR-ACQ-006` → `ExtractionFailed` (it currently returns `PlanInvalid`), `SNR-ACQ-001`/`-008`/`-013` →
`ExtractionFailed`, `-002` → `RateLimited`, `-003` → `Blocked`, `-004` → `DisallowedByRobots`,
`-011` → `ChallengePaused`, freeing `SNR-ACQ-009` entirely. Add the `SNR-ACQ-012`, `SNR-ACQ-013` and
`ChallengePaused` rows to `docs/sanare/tech-design.md` §7.7 and §9.2.5, and correct the `source`→`host`
tag wording in this spec's §"Rate limiting and politeness". Depends on: —

**T2 — Policy model.** Extend `AcquisitionOptions` with `RateLimitOptions` (`Mode`,
`RequestsPerMinute` = 20, `Burst` = 5, `MaxRequestsPerMinute`, `MaxConcurrencyPerHost` = 2,
`MinHostDelay` = 1500 ms, `JitterFraction` = 0.20), `RobotsOptions` (`Enabled`, `CacheLifetime` = 24 h,
`FetchRetryBudget`), `RetryOptions` (`MaxAttempts` = 3, `BaseDelay` = 500 ms, `MaxDelay` = 30 s,
`RetryAfterCap` = 120 s), `BreakerOptions` (`BlockThreshold` = 5, `BlockWindow` = 5 min,
`OpenDuration` = 30 min, `ChallengeThreshold` = 5), `CacheOptions` (`Enabled`, `MinFreshness` = 5 min,
`MaxFreshness` = 7 days, `Root`), `MaxRedirects` = 10, and `MaxDiscoveryDocumentBytes` = 512 KiB. Add
`HostOverrides`/`SourceOverrides` dictionaries. All records with validating constructors so a nonsensical
configuration fails at composition, not on the first request. Depends on: —

**T3 — `Content/` extraction.** Lift `ReadBoundedAsync`, `ValidateContentType` and `ResolveCharset` out of
`HttpContentAcquirer` into `Sanare.Http/Content/BoundedStreamReader.cs`, `ContentTypeGate.cs` and
`CharsetDetector.cs` as pure, independently testable types, preserving the existing precedence
(Content-Type → BOM → `<meta charset>` over the first 8 KiB → UTF-8) and adding the missing warning
diagnostic on the UTF-8 fallback. `HttpContentAcquirer` delegates to them so the Core transport keeps
working unchanged. Depends on: T2.

**T4 — `Politeness/` core.** `HostLimiterRegistry` (implementing `IHostLimiterRegistry`) holding one
`PartitionedRateLimiter<string>` token bucket and one `SemaphoreSlim` per host, exposed as a process-wide
singleton so two concurrent runs share a budget. `HostBudget` carries the resolved per-host settings;
`PolitenessDelay` computes `max(configuredDelay, robotsCrawlDelay)` ± 20 % jitter from an injected
`Random` (seeded in tests) and an injected `TimeProvider`. Leases are acquired in a `using` so cancellation
during a delay releases them; requests queue rather than fail. Emit `sanare.acquisition.delay`. Depends
on: T2.

**T5 — `AdaptiveRateController`.** AIMD over the T4 bucket: additive increase per clean window, immediate
halving on `429`/`503`/`403`/challenge, clamped to `RateLimit.MaxRequestsPerMinute`, never increasing in
response to a block. Publish the effective rate through `ScraperMetrics.SetEffectiveRateLimit(value, host)`.
Inert unless `RateLimit.Mode == Adaptive`. Depends on: T4.

**T6 — `Robots/`.** `RobotsTxtParser` (`User-agent`, `Disallow`, `Allow` with longest-match-wins,
`Crawl-delay`, `Sitemap`; identity token first, `*` fallback; malformed lines skipped, not fatal);
`RobotsRuleSet`; `RobotsPolicy` implementing `IRobotsPolicy` with the 24 h in-memory + on-disk
`cache/http/robots/` cache, a short retry budget, and fail-open on unreachable (404 ⇒ no restrictions).
Evaluation happens **before a socket is opened for the target**: in `Compliance`, an applicable `Disallow`
throws `SNR-ACQ-004`; in `Stealth`, it proceeds down the normal governed path and records the decision via
`ComplianceReporter` (`ComplianceReport.RobotsDecision` already exists). `Crawl-delay` feeds T4's floor in
both modes. Robots fetches use a dedicated minimal path, not the target pipeline, to avoid recursion.
Depends on: T4, T2.

**T7 — `Resilience/` retry.** `AcquisitionResiliencePipeline` classifying responses into
retry / no-retry / block-signal / not-found, with ≤3 retries on `408`/`425`/`429`/`500`/`502`/`503`/`504`
and socket/timeout, exponential base 500 ms with full jitter capped at 30 s. `RetryAfterPolicy` parses both
the delta-seconds and HTTP-date forms and fails `SNR-ACQ-002` immediately — without sleeping — beyond the
120 s cap. `403` and `404`/`410` never retry; `404`/`410` are returned to the caller intact. Transport
failure after the budget is exhausted raises `SNR-ACQ-001`. All waits go through the injected
`TimeProvider`. Depends on: T2, T4.

**T8 — `BlockCircuitBreaker`, `ChallengeDetector`, `IChallengeHandoff`.** Per-host streak state with two
distinct open states: a generic 403 streak (5 within 5 min) opens for 30 min, fails fast with
`SNR-ACQ-003`/`Blocked`, and auto-closes; a hard challenge/IP-block signature opens indefinitely into
`SNR-ACQ-011`/`ChallengePaused` with no auto-close, exiting only via a slow widening re-probe (never faster
than the 30-min baseline) or an operator hand-off. `ChallengeDetector` is signature-based (interstitial
markers in a small body, `cf-mitigated`-style headers) and reuses `WallClassifier`'s
`WallClassification.Challenge` rather than duplicating detection. `IChallengeHandoff.OpenAsync(sourceId)`
is declared with **zero in-pipeline callers**, throws immediately under `ExecutionMode.OfflineFixture` or a
CI profile, runs exactly one supervised clean probe on success, closes the breaker, and logs
`ManualChallengeHandoffResolved`. Emit `sanare.acquisition.blocked` and
`sanare.acquisition.challenge_paused`. Depends on: T7, T1.

**T9 — `Caching/`.** `IHttpResponseCache` + `FileHttpResponseCache` over two-level hash directories
`cache/http/ab/cd/{key}`, storing body plus a header subset with `Set-Cookie` removed. `CachePolicy`
computes freshness from `Cache-Control`/`Expires` clamped to [5 min, 7 days], never writes on `no-store`
(fixture capture still proceeds), and issues `If-None-Match`/`If-Modified-Since` when `ETag`/`Last-Modified`
are present. A `304` returns the cached body with `Origin = ContentOrigin.Cache`. Publish
`sanare.cache.hit_ratio`. Depends on: T2.

**T10 — Redirect policy.** Disable `HttpClientHandler` auto-redirect and walk the chain explicitly: ≤10 hops
then `SNR-ACQ-008`; a hop landing on `http://` raises `SNR-ACQ-013`; every cross-host hop re-enters T6's
robots check and T4's limiter for the destination host before being followed. Depends on: T6, T4.

**T11 — `Discovery/`.** `DiscoveryDocumentResolver` reads the `llms.txt` reference out of the parsed
robots document, requires a same-host `https://` target, and fetches it **through the normal
`IContentAcquirer` path** so identity, limiter, cache, retry, breaker and redaction all apply unchanged.
512 KiB streaming abort ⇒ `SNR-ACQ-010`. Every resolve/fetch/parse failure ⇒ `SNR-ACQ-009` at warning
severity: non-fatal, no retry escalation, no shared breaker trip, no browser fallback. Success is captured
to the fixture corpus with page role `discovery-llms`. Depends on: T6, T7, T9.

**T12 — Assemble `GovernedContentAcquirer` and wire the runner.** Compose, in order: robots gate →
limiter/politeness lease → cache lookup → resilience pipeline around the Core transport → redirect walk →
breaker accounting → adaptive feedback → fixture capture. Every response, including error bodies, is
offered to the corpus. Inject it into `AcquisitionScrapeRunner` in place of the bare `HttpContentAcquirer`,
preserving the existing single capped consent retry and `SNR-ACQ-005` behaviour. Offline short-circuits
before any of it. Emit `sanare.acquisition.requests` and the `sanare.acquisition.fetch` span. Depends on:
T3, T5, T6, T7, T8, T9, T10, T11.

**T13 — Architecture tests.** Assert that no type outside the acquisition boundary constructs an
`HttpClient` for target traffic (reflection over `src/` assemblies, with the browser-tier exemption named
explicitly), and that `IChallengeHandoff` has zero call sites inside `src/`. Both are constraints this spec
states as testable; without the tests they are prose. Depends on: T12.

**T14 — Test harness and suites.** Add a scripted `HttpMessageHandler` and a local `FakeTimeProvider` to
`Sanare.Http.Tests` (see "Deviations recorded during implementation" — WireMock.Net was not adopted);
author `Data/` bodies (`lenovo-tablets-page1.html`, `robots-allow.txt`,
`robots-disallow-tablets.txt`, `challenge-interstitial.html`, `robots-with-llms-reference.txt`, `llms.txt`;
`consent-wall.html` is already covered by the existing `consent-wall-*.html` files). Write
`HttpContentAcquirerTests.cs` plus the five companion files named in the Test Module. No test sleeps in
real time; a fake `IFixtureCorpus` asserts capture calls. Depends on: T12.

**T15 — Doc reconciliation.** Update this component's status note in `docs/features/overview.md` (it stays
`partial` only if browser escalation remains out — otherwise flip it), replace the `DEVELOPMENT.md`
acquisition todo's prose with a link to this plan, and fold the T1 catalog rows and the retry/politeness
delta into `docs/sanare/tech-design.md` §7.4/§7.6/§7.7. Also reconcile this document's own File Structure
block with the as-built layout and record every deviation. Depends on: T14.

### Verification matrix

| AC-ID | Covered by | Test kind |
|---|---|---|
| AC-008 | T4 sixty queued requests over a fake clock asserting a 20/min pacing envelope | Integration |
| AC-009 | T7 scripted handler returning `Retry-After: 5` then `200`, asserting exactly one retry and a 5 s virtual wait | Integration |
| AC-009b | T7 `Retry-After: 600` test asserting `SNR-ACQ-002` with zero elapsed virtual time | Unit |
| AC-010 | T8 five `403`s opening the breaker, a sixth request touching no socket, and closure after 30 virtual minutes | Integration |
| AC-010b | T8 four `403`s then a `200`, asserting the streak resets and the breaker stays closed | Unit |
| AC-011 | T6 `Compliance` disallow test asserting `SNR-ACQ-004` and zero requests to the target host | Integration |
| AC-011a | T6 `Stealth` disallow test asserting the request proceeds through the governed path and `ComplianceReport.RobotsDecision` records it | Integration |
| AC-011b | T6 robots `404` test asserting both modes proceed unrestricted | Unit |
| AC-012 | T12 offline test with a connect-throwing handler asserting a fixture-origin result and no socket | Integration |
| AC-027 | T4 two concurrent `RunAsync` calls against one host asserting a single shared limiter instance and a combined budget | Integration |
| AC-ACQ-001 | T6 `Crawl-delay: 10` against a configured 2 s delay, asserting the 10 s floor wins | Unit |
| AC-ACQ-002 | T9 `ETag` + `304` test asserting `Origin = Cache` and no body transfer | Integration |
| AC-ACQ-003 | T9 `no-store` test asserting nothing under `cache/http/` and a fixture capture still offered | Unit |
| AC-ACQ-004 | T3 32 MiB stub asserting `SNR-ACQ-007` and bounded peak memory | Integration |
| AC-ACQ-005 | T3 exactly-16 MiB body accepted | Unit |
| AC-ACQ-006 | T10 eleven-hop chain failing `SNR-ACQ-008` paired with a ten-hop chain succeeding | Integration |
| AC-ACQ-007 | T1 `http://` target asserting `SNR-API-001` before any connection attempt | Unit |
| AC-ACQ-008 | T3 `application/pdf` response asserting `SNR-ACQ-006` | Unit |
| AC-ACQ-009 | T7 `503` then `200`, asserting one retry and success | Integration |
| AC-ACQ-010 | T7 `403` asserting no retry and exactly one request | Unit |
| AC-ACQ-011 | T4 cancellation during a politeness delay asserting a sub-100 ms `OperationCanceledException` and a released lease | Unit |
| AC-ACQ-012 | T12 successful fetch asserting the fake corpus received the correct source id, page role and tier | Integration |
| AC-ACQ-013 | T3 `charset=ISO-8859-1` Dutch body asserting no mojibake | Unit |
| AC-ACQ-014 | T3 charset-less body asserting UTF-8 and a warning diagnostic | Unit |
| AC-ACQ-015 | T6 robots unreachable on three attempts, asserting the request proceeds, a warning is emitted, and the compliance report records the decision | Integration |
| AC-ACQ-016 | T10 cross-host redirect asserting the destination's robots, crawl-delay and limiter are applied | Integration |
| AC-ACQ-017 | T11 `llms.txt` fetched via the normal path, captured with page role `discovery-llms` | Integration |
| AC-ACQ-018 | T11 discovery failure asserting a non-fatal `SNR-ACQ-009`, unaffected page acquisition, and no browser fallback | Integration |
| AC-ACQ-019 | T11 600 KiB discovery body asserting a streaming `SNR-ACQ-010` abort | Integration |
| AC-ACQ-020 | T5 clean-run trajectory asserting a monotonic climb bounded by the configured ceiling | Unit |
| AC-ACQ-021 | T5 `429`/`403`/challenge trajectory asserting immediate halving, a restarted climb, and no increase on a block | Unit |
| AC-033 | T8 five hard-challenge signatures asserting `ChallengePaused`/`SNR-ACQ-011`, no auto-close, and no requests during the pause | Integration |
| AC-ACQ-022 | T8 hand-off followed by one clean probe, asserting closure and a `ManualChallengeHandoffResolved` log | Integration |
| AC-ACQ-023 | T8 `OpenAsync` under `ExecutionMode.OfflineFixture` / a CI profile asserting an immediate throw and no browser launch | Unit |

### Deferred scope

These are deliberately out of this component's landing and belong in the `overview.md` status note:

- **Browser-tier escalation.** `AcquisitionTier.Browser` requests still fail at the transport; driving a
  page belongs to `browser-tier` (#8), which owns the only other permitted `HttpClient`.
- **Audited Stealth capability implementations.** The mode gate, the robots audit record and the compliance
  report land here; proxy rotation and validated TLS/JA3 or fingerprint profiles are provider-backed
  capabilities (DR-006) with no provider yet.
- **Streaming responses.** `AcquiredContent` remains a fully-buffered `byte[]` bounded at 16 MiB; a
  streaming surface would change the contract for every consumer and is not required by any AC here.
- **Bindable configuration.** `AcquisitionOptions` is constructed in code. `IOptions`/`IConfiguration`
  binding, validation-on-startup and the DI extension methods belong to `hosting-configuration` (#17).
- **Telemetry export.** Instruments are emitted through the existing `ScraperMetrics` catalog; exporters,
  dashboards and the alerting rules belong to `observability` (#16).
- **HTTP-tier pagination end to end.** `GovernedContentAcquirer` satisfies the `IPageSource` seam
  `pagination-engine` (#10) defines, but wiring a live multi-page crawl is that component's work.
