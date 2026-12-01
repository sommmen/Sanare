# Agent Framework and OmniRoute Integration

> Design for plan authoring and healing: exact packages, configuration, and failure behaviour.
> Source: GitHub issue #58; refines docs/sanare/tech-design.md §7.1, §9.2.4, §13.2, DR-010, DR-012, DR-015.
> Status: **proposed — needs human approval before `Sanare.Agents` is implemented**
> Created: 2026-12-01

| Field | Value |
|-------|-------|
| Component | agent-framework-integration (cross-cuts `authoring-workflow`, `healing-workflow`, `agent-toolset`, `hosting-configuration`, `observability`) |
| Priority | P0 (gates rows 12–15 of the [feature index](overview.md)) |
| Tech Design | §6.3 (`Sanare.Agents`), §7.1, §7.6 (LLM retry row), §8.3.2–8.3.3, §9.2.4, §13.2, DR-010, DR-012, DR-015 |
| Depends On | scrape-api-contracts, extraction-plan-model, script-repository, fixture-corpus, plan-runtime |
| Blocks | authoring-workflow, agent-toolset, healing-workflow, quality-evaluator wiring, hosting-configuration (model profiles), sample-app-lenovo `--live`/`capture`/`approve` |

## Purpose

The existing specs say *that* authoring and healing run on the Microsoft Agent Framework behind named model
profiles that may point at an OmniRoute gateway. They do not pin the packages, say how a profile is built and
configured, or say what happens when the model endpoint fails. This document does, so the implementation of
`Sanare.Agents` has no open integration question.

Everything below was checked on 2026-12-01 against the real NuGet packages (compile and run spike, see
[Verification](#verification)) and a live OmniRoute 3.8.54 gateway. Items that could not be exercised are listed
under [Not verified](#not-verified) and become implementation tests, not assumptions.

## Decisions

| # | Decision | Reason |
|---|----------|--------|
| D1 | Agent Framework **1.28.0** (not the 1.20.0 the other docs cite), `Microsoft.Extensions.AI` **10.11.1** | 1.20.0 is eight GA releases old. 1.28.0 depends on `Microsoft.Extensions.AI` 10.11.0; 10.11.1 is its GA patch. `Microsoft.Extensions.AI` 11.x exists but Agent Framework 1.28.0 is built against 10.11.x, so 11.x is not taken until Agent Framework moves. |
| D2 | `Sanare.Agents` references no provider SDK. The OpenAI-compatible client lives in a new optional package `Sanare.Agents.OpenAICompatible` | Keeps `OpenAI`/`System.ClientModel` out of consumers that bring their own `IChatClient` (Azure OpenAI, local model). Matches hosting-configuration's rule that provider-specific setup is not the core package's job. |
| D3 | OmniRoute is reached through its OpenAI-compatible `/v1` endpoint with the `OpenAI` .NET SDK. There is no OmniRoute-specific code path in workflows (AC-AUT-022) | OmniRoute serves `/v1/chat/completions` with Bearer auth, routes by model id or combo name, and returns standard `usage`. |
| D4 | Retry happens in exactly one place: the SDK retry policy (3 retries, §7.6). Workflows never re-issue a failed call | Prevents multiplied retries and double-billing. |
| D5 | Sanare never falls back from one profile to another at runtime. Fallback between models is the gateway's job (an OmniRoute combo); fallback between **roles** happens only at registration time ("Healing" absent ⇒ "Authoring") | Silent cross-profile fallback would hide cost and quality changes from the budget ledger. |
| D6 | Spend is read from the response, never estimated by default. With OmniRoute that is the `X-OmniRoute-Response-Cost` header; otherwise a configured token price | Budget enforcement (DR-012) needs real cost. A missing cost source with a budget set is a configuration error, not a guess. |
| D7 | Instrumentation stays at the agent layer only (DR-015, single-layer rule); the host detects a violating client by interface, not by convention | Verified detectable, see [Telemetry](#telemetry). |

## Packages

New projects (no source exists yet; §6.3 names the first two):

| Project | Package references | Notes |
|---------|--------------------|-------|
| `Sanare.Agents` | `Microsoft.Agents.AI` 1.28.0, `Microsoft.Agents.AI.Workflows` 1.28.0, `Microsoft.Agents.AI.Workflows.Generators` 1.28.0 (`PrivateAssets="all"`), `Microsoft.Extensions.AI` 10.11.1; project refs to `Sanare.Core`, `Sanare.Http` | `Microsoft.Agents.AI.Abstractions` 1.28.0 arrives transitively. The **Generators** package is mandatory: executors use `[MessageHandler]` on a `partial` class, and without it the build fails with CS0534 (`ConfigureProtocol` not implemented). It is a development dependency and adds nothing at runtime. |
| `Sanare.Agents.OpenAICompatible` | `Microsoft.Extensions.AI.OpenAI` 10.11.1 (brings `OpenAI` 2.14.0 and `System.ClientModel` 1.16.0), project ref to `Sanare.Agents` | Optional. Builds the `IChatClient` for any OpenAI-compatible endpoint, OmniRoute included. |
| `Sanare.Extensions.Hosting` | project refs to `Sanare.Agents` | Unchanged apart from the options in [Configuration](#configuration). |

Add to `Directory.Packages.props` (central package management is already on):

```xml
<PackageVersion Include="Microsoft.Agents.AI" Version="1.28.0" />
<PackageVersion Include="Microsoft.Agents.AI.Workflows" Version="1.28.0" />
<PackageVersion Include="Microsoft.Agents.AI.Workflows.Generators" Version="1.28.0" />
<PackageVersion Include="Microsoft.Extensions.AI" Version="10.11.1" />
<PackageVersion Include="Microsoft.Extensions.AI.OpenAI" Version="10.11.1" />
```

**Do not reference:**

| Package | Why not |
|---------|---------|
| `Microsoft.Agents.AI.Hosting` | Preview only (latest `1.28.0-preview.*`); plain DI is sufficient (§9.2.4). |
| `Microsoft.Agents.AI.Foundry` | Preview only (latest `1.28.0-preview.*`). This corrects §7.1, which lists it as GA at 1.20.0. |
| `Microsoft.Agents.AI.AzureAI` | Abandoned at `1.0.0-rc5`. |
| `Microsoft.Agents.AI.OpenAI` | Not needed: `Sanare.Agents` consumes `IChatClient`, not an OpenAI client type. |

**Evaluation-only API.** Some Agent Framework members raise diagnostic `MAAI001` ("for evaluation purposes only"),
for example `OpenTelemetryAgent.DefaultSourceName`. With `TreatWarningsAsErrors` this fails the build, so
`Sanare.Agents` must not use `MAAI001` members and must not suppress the diagnostic project-wide. Pass the source
name explicitly instead.

**Renovate.** Keep Agent Framework and `Microsoft.Extensions.AI` in one `packageRules` group so they move together,
with no automerge: the offline suite uses a scripted `IChatClient`, so a behavioural change in the real pipeline would
not turn CI red.

## Building a model profile

A profile is one named `IChatClient` registration (`"Authoring"`, `"Healing"`, optional per-source overrides). The
OpenAI-compatible helper builds it like this (compiled and run against OmniRoute during the spike):

```csharp
var options = new OpenAIClientOptions
{
    Endpoint = new Uri(profile.Endpoint),            // e.g. http://localhost:20128/v1
    NetworkTimeout = profile.CallTimeout,            // default 120 s per call
    RetryPolicy = new BoundedRetryPolicy(profile.MaxRetries, profile.MaxRetryAfter),
};
options.AddPolicy(new GatewayTelemetryPolicy(profile), PipelinePosition.PerCall);

IChatClient client = new OpenAIClient(new ApiKeyCredential(apiKey), options)
    .GetChatClient(profile.Model)                    // a model id or an OmniRoute combo name
    .AsIChatClient();
```

Two small classes carry the failure behaviour and are the only provider-specific code:

- `BoundedRetryPolicy : ClientRetryPolicy` — 3 retries, full-jitter backoff (base 500 ms, cap 30 s), honours
  `Retry-After` up to `MaxRetryAfter` (120 s) and returns the response unretried beyond it (§7.6).
- `GatewayTelemetryPolicy : PipelinePolicy` — runs per call. It sends `X-OmniRoute-No-Cache: true` (a cached answer
  would replay an earlier attempt's output and defeat the repair loop), and reads the response headers to report
  `SpendReport(cost, model, provider, tokensIn, tokensOut, fallbackAttempts)` to the budget ledger. It is a no-op for
  non-OmniRoute endpoints (no `X-OmniRoute-*` headers).

The agent is then built once per run in `Sanare.Agents`:

```csharp
AIAgent agent = chatClient
    .AsAIAgent(instructions, name: "authoring", tools: toolset.AsTools())
    .AsBuilder()
    .UseOpenTelemetry(sourceName: ScraperTelemetry.AgentActivitySourceName,
                      configure: a => a.EnableSensitiveData = options.EnableSensitiveData)
    .Build();
```

Structured output uses `agent.RunAsync<ExtractionPlanDraft>(...)`; this sends a JSON-schema response format, which
OmniRoute accepted and honoured in the spike. Tool calls (`AIFunctionFactory.Create`) work through an OmniRoute
combo.

## Configuration

### Code and `IConfiguration`

`AddChatClient(role, factory)` from §9.2.4 stays the primitive. For OpenAI-compatible endpoints,
`Sanare.Agents.OpenAICompatible` adds a binder that reads one section per role:

```jsonc
{
  "Sanare": {
    "ModelProfiles": {
      "Authoring": {
        "Endpoint": "http://localhost:20128/v1",
        "Model": "daily-coding",
        "ApiKey": "<from user-secrets or environment, never committed>",
        "CallTimeout": "00:02:00",
        "MaxRetries": 3,
        "MaxRetryAfter": "00:02:00",
        "CostSource": "OmniRouteHeader",
        "ExpectedContextTokens": 100000
      },
      "Healing": {
        "Endpoint": "http://localhost:20128/v1",
        "Model": "daily-coding-low",
        "ApiKey": "<...>",
        "CostSource": "OmniRouteHeader"
      }
    }
  }
}
```

```csharp
services.AddSanare(o => { /* §9.2.4 */ })
    .AddOpenAICompatibleChatClients(configuration.GetSection("Sanare:ModelProfiles"));
```

### Profile options

| Option | Default | Valid | Meaning |
|--------|---------|-------|---------|
| `Endpoint` | none (required) | absolute `http(s)` URI ending at the API root (`…/v1`) | Gateway base URL. `https` required unless the host is loopback. |
| `Model` | none (required) | non-empty | Model id or OmniRoute combo/alias sent as `model`. Sanare never interprets it. |
| `ApiKey` | none | non-empty when `Endpoint` is not loopback | Bearer secret. The SDK needs a non-empty credential even when a local gateway ignores it (the local OmniRoute accepted any key), so loopback endpoints may use the literal placeholder. Never logged, never written to the state root, redacted from the resolved-configuration log. |
| `CallTimeout` | 120 s | 5 s – 10 min | Per call (not per run). The per-run limit stays 30 min (§7.6). |
| `MaxRetries` | 3 | 0 – 5 | Transport/5xx/429 retries inside the SDK. |
| `MaxRetryAfter` | 120 s | 0 – 10 min | Longest `Retry-After` honoured. |
| `CostSource` | `OmniRouteHeader` | `OmniRouteHeader`, `TokenPricing` | How spend is measured (D6). |
| `InputPricePerMillion`, `OutputPricePerMillion` | none | ≥ 0, USD | Required when `CostSource = TokenPricing`; the fallback when a header is missing and prices are set. |
| `SendNoCacheHeader` | `true` | bool | Sends `X-OmniRoute-No-Cache: true`. |
| `ExpectedContextTokens` | none | > 0 | Optional. If set, a startup/health check warns when the gateway reports a smaller `context_length` for `Model` than the 60 000-token prompt budget (§7.4) needs. |

Per-source override: `SourceOptions.AuthoringProfile` and `SourceOptions.HealingProfile` (nullable strings naming a
registered profile). Resolution order: source override → role profile → (Healing only) `"Authoring"`. An override
naming an unregistered profile fails startup with `SNR-CFG-008`.

### Startup validation (adds to the hosting-configuration table)

| Invariant | Result |
|-----------|--------|
| No `"Authoring"` and no `"Healing"` profile | `SNR-CFG-005` (existing) |
| `Endpoint` not an absolute `http(s)` URI, non-loopback `http`, or missing `Model` | `SNR-CFG-007` |
| Source names an unregistered profile | `SNR-CFG-008` |
| Source has `MonthlyLlmBudget` and a resolved profile whose `CostSource = TokenPricing` lacks prices | `SNR-CFG-009` |
| Registered profile client reports `GetService<OpenTelemetryChatClient>() != null` | `SNR-OBS-002` (existing, now precisely defined) |
| `Healing` absent | information log: falling back to `"Authoring"` (existing AC-HC-021) |

Validation never makes a model call: `ValidateOnStart` is offline, so CI and `OfflineFixture` hosts start without a
gateway. Reachability is a health check (below).

### Health check

`ChatClientHealthCheck` reports per profile, without spending tokens: `GET {Endpoint}/models` (OmniRoute answered 200
with the catalog), then checks that `Model` is listed. Result mapping: unreachable ⇒ `Unhealthy`; reachable but model
absent or `context_length` below `ExpectedContextTokens` ⇒ `Degraded`; authentication rejected ⇒ `Unhealthy`.
Endpoints that do not implement `/models` report `Healthy` with a "model list unavailable" note rather than failing.

## Telemetry

- The agent is the only instrumented layer. With `UseOpenTelemetry(sourceName: "Experimental.Microsoft.Agents.AI")`
  the spike observed chat spans emitted under that source; the agent embeds its own OpenTelemetry chat slot, so
  nothing wraps the profile's `IChatClient`.
- **Duplicate detection (SNR-OBS-002):** a client built with `ChatClientBuilder.UseOpenTelemetry()` is detectable via
  `chatClient.GetService<OpenTelemetryChatClient>() is not null` (verified true when wrapped, false when not). The
  hosting validator runs this check for every registered profile. A host that registers a pre-instrumented client
  therefore fails fast instead of double-counting tokens.
- Register `Microsoft.Agents.AI.Workflows` as an additional activity source and enable
  `WorkflowBuilder.WithOpenTelemetry(...)` so executor/superstep spans nest under the Sanare authoring and heal spans.
  This is an addition to the three sources listed in observability.md and AC-021.
- Spend metrics (`sanare.budget.spent_ratio`, `sanare.authoring.tokens`) come from `SpendReport`, not from span
  attributes, so they survive sampling.
- `EnableSensitiveData` follows the existing rule (§11.3, SNR-OBS-003): off unless the state root is encrypted.

## Provenance

Plan commit messages and `PlanAuthored` events record three distinct values:

| Field | Value | Source |
|-------|-------|--------|
| `modelProfile` | `"Authoring"` | Sanare registration |
| `route` | the configured `Model` (a combo name such as `daily-coding-low`) | configuration |
| `model` | the model that actually answered (`claude-haiku-5-5` in the spike) | response body `model` and `X-OmniRoute-Model` |

With a combo the served model can differ call to call, so `model` is the set of distinct served models for the run
(first-served first). This keeps DR-010's reproducibility requirement honest when the gateway fails over.

## Budget and cost

1. **Preflight (existing, Step 0):** `spent_ratio ≥ 1.0` ⇒ `SNR-AUTH-007` before any probe or model call.
2. **Per call:** every completed call reports its cost to the per-source, per-month ledger (an append-only file under
   `{StateRoot}/telemetry/`, rewritten atomically like the health index). Cost is `X-OmniRoute-Response-Cost` (USD).
   OmniRoute reports `0` for free or unpriced models; that is recorded as 0, not as "missing".
3. **Between attempts (new):** after each loop attempt the workflow re-reads the ledger. If the source has reached its
   cap, the run stops with `SNR-AUTH-007`, keeps the best attempt on its branch, and does not start another model
   call. One in-flight call can overshoot the cap by at most its own cost; this bound is accepted and documented, not
   hidden.
4. **Header missing** (gateway does not send it, or a transport error hid the response): if prices are configured, the
   spend is `tokens × price` from the response `usage` and a warning is logged; otherwise the workflow stops
   fail-closed with `SNR-LLM-007`, because an unmetered call would silently break DR-012.
5. A semantic-cache hit reports cost 0. `X-OmniRoute-No-Cache` is sent so a repair attempt is never served a prior
   attempt's answer.

## Failure behaviour

New error area **`LLM`** (`SNR-LLM-nnn`), model-endpoint failures, to be added to §7.6's taxonomy and §7.7 when
implemented. HTTP statuses are what the OpenAI SDK surfaces; the OmniRoute body for an unknown model was observed as
`400` with `error.type = invalid_request_error`, `error.code = bad_request` and the message "Unable to determine
provider for model …".

| Failure | Detected as | Retries | Counts toward attempt budget | Code | Outcome |
|---------|-------------|---------|------------------------------|------|---------|
| Network error, timeout, 5xx, 408/425 | transport exception or 5xx after `MaxRetries` | 3 (SDK) | **No** (§7.6: only validation failures consume attempts) | `SNR-LLM-001` ModelEndpointUnreachable | Authoring: `AuthoringFailed`, checkpoint kept, resumable. Healing: **deferred**; retried on the next trigger, human alert after three deferrals (as `SNR-HEAL-004`). |
| 401 / 403 | response status | none | No | `SNR-LLM-002` ModelAuthenticationFailed | Fail the run; mark the profile unhealthy; later runs fail fast on that profile until the health check passes. The key is never echoed. |
| Unknown model or combo (400/404 naming the model) | status plus error code | none | No | `SNR-LLM-003` ModelNotFound | Fail the run with the configured `Model`; health check shows `Degraded`. A configuration error, not an incident. |
| 429 | status, `Retry-After` | within `MaxRetryAfter` | No | `SNR-LLM-004` ModelRateLimited | If the wait exceeds `MaxRetryAfter`, fail immediately (mirrors `SNR-ACQ-002`). Never retried by the workflow. |
| Context length exceeded | 400 with a context/length error code | none | **Yes** | `SNR-LLM-005` ModelContextExceeded | Tighten the reducer and retry within the existing prompt-budget escalation (AC-AUT-004/005); if one field alone does not fit, `SNR-AUTH-004`. |
| Output cut off (`finish_reason = length`) | finish reason | none | **Yes** (as invalid output) | `SNR-LLM-006` ModelResponseTruncated | Handled like `SNR-AUTH-005`: the attempt counts; two in a row fail the run. |
| Output not valid for the schema | `RunAsync<T>` parse failure | none | **Yes** | `SNR-AUTH-005` (existing) | Existing behaviour. |
| Cost unobservable and no prices | header absent | none | n/a | `SNR-LLM-007` SpendUnreported | Stop fail-closed after the call. |
| Budget reached mid-run | ledger re-read | none | n/a | `SNR-AUTH-007` (existing) | Stop, keep best attempt (see Budget step 3). |
| Gateway fails over inside a combo | `X-OmniRoute-Fallback-Attempts > 0` | gateway-side | No | none | Not an error. Recorded in provenance and as a span attribute. |
| Cancellation | `CancellationToken` | none | No | none | Stop within one node, keep checkpoint (AC-AUT-015). |

Rules that apply to all rows:

- A failed call never produces a partial plan commit and never moves an approval tag.
- A failure the workflow classifies as transient never edits the plan; a persisted checkpoint lets `ResumeAsync`
  continue from the last superstep (§8.3.2). `SNR-AUTH-006` (checkpoint store unwritable) stays fatal.
- Error messages carry the profile name, status and OmniRoute `error.code`; never the request body, the response
  body, the key, or page content (§7.6 principle 6).
- No component retries across profiles (D5) or substitutes a different `Model` after a failure.

## Impact on existing specs

These are consequential edits for the implementer; this change only records them and updates the pins.

| Document | Change when implementing |
|----------|--------------------------|
| tech-design §7.1, authoring/healing "Dependencies" | Pins move from 1.20.0 / 10.9.0 to 1.28.0 / 10.11.1 (done in this change). |
| tech-design §6.3 | Add `Sanare.Agents.OpenAICompatible`. |
| tech-design §7.6 / §7.7 | Add the `LLM` area and `SNR-LLM-001…007`; add `SNR-CFG-007…009`. |
| hosting-configuration | Add `AuthoringProfile`/`HealingProfile` source options, the three CFG rows, the profile binder, and the OTel-layer check. |
| authoring-workflow, healing-workflow | Between-attempt budget check; `SNR-LLM-*` rows in Error Handling; provenance fields. |
| observability | Add the `Microsoft.Agents.AI.Workflows` source and the `route`/`model` tags. |

## Implementation plan

| Task | Deliverable | Verified by |
|------|-------------|-------------|
| T1 | `Sanare.Agents` and `Sanare.Agents.OpenAICompatible` projects, central package versions, solution entries, `dotnet build` clean with `TreatWarningsAsErrors` | `dotnet build Sanare.slnx` |
| T2 | `BoundedRetryPolicy`, `GatewayTelemetryPolicy`, profile options and binder, `AddOpenAICompatibleChatClients` | unit tests with a stub `HttpMessageHandler` (the SDK accepts `HttpClientPipelineTransport`) |
| T3 | Options validators for `SNR-CFG-007…009` and the OTel-layer check | options-validation tests |
| T4 | Spend ledger and `SpendReport` plumbing, between-attempt budget check | unit tests at and over the cap; no model call after the cap |
| T5 | Failure mapping table above into typed outcomes | table-driven tests, one case per row |
| T6 | `ChatClientHealthCheck` | handler-stubbed health tests |
| T7 | Optional live contract test against a local OmniRoute, trait `Category=OmniRoute`, excluded from CI like `Category=Browser` | run manually; asserts structured output, tool call, cost header |

Tests use a scripted `IChatClient` (existing convention) plus a stubbed `HttpMessageHandler` for the policies; no test
needs a network or a gateway except T7.

## Verification

Run on 2026-12-01.

| Check | Result |
|-------|--------|
| NuGet: `Microsoft.Agents.AI`, `.Abstractions`, `.Workflows`, `.OpenAI`, `.Workflows.Generators` | stable 1.28.0 is latest GA; `.Hosting` and `.Foundry` have only `1.28.0-preview.*` |
| 1.28.0 dependency graph | targets `Microsoft.Extensions.AI` 10.11.0; `.OpenAI` brings `OpenAI` 2.14.0, `System.ClientModel` 1.16.0 |
| Compile spike, `net10.0`, `-warnaserror` | builds with the five packages above: `AsAIAgent`, `.AsBuilder().UseOpenTelemetry(sourceName, configure)`, `RunAsync<T>`, `CreateSessionAsync`/`SerializeSessionAsync`, `RequestPort.Create<,>`, `WorkflowBuilder.AddEdge(...).Build(validateOrphans: true)`, `InProcessExecution.RunStreamingAsync` with a `CheckpointManager.CreateJson(FileSystemJsonCheckpointStore)`, `StreamingRun.SendResponseAsync`, `OpenAIClientOptions.{Endpoint, NetworkTimeout, RetryPolicy, AddPolicy}`, a `ClientRetryPolicy` subclass overriding `GetNextDelay`/`ShouldRetry`/`OnTryComplete`, a `PipelinePolicy` |
| Without the Generators package | build fails CS0534 on a `[MessageHandler]` executor |
| `OpenTelemetryAgent.DefaultSourceName` | triggers `MAAI001` as an error |
| Live run against OmniRoute 3.8.54 (`daily-coding-low`) | agent with one tool and `RunAsync<PlanDraft>`: tool called, typed result returned, usage 600/73 tokens; per-call `x-omniroute-response-cost` and `x-omniroute-model` captured in a `PipelinePolicy` |
| Gateway behaviour | `response_format: json_schema` honoured; cost header present on non-streaming and streaming responses; served model in the body `model` and `x-omniroute-model`; `GET /v1/models` lists the four `daily-coding*` combos with `context_length`, `max_output_tokens` and `capabilities.tool_calling`; unknown model ⇒ 400 `bad_request` |
| Telemetry | agent-level `UseOpenTelemetry` emitted `chat` spans under `Experimental.Microsoft.Agents.AI`; `GetService<OpenTelemetryChatClient>()` true only for a client wrapped with `ChatClientBuilder.UseOpenTelemetry()` |

## Not verified

These need implementation tests; this design states the required behaviour but not an observed one:

- Whether the SDK's default retry path honours `Retry-After` and how `BoundedRetryPolicy` sees it on 429.
- The exact 401/403 response of a remote, key-enforcing OmniRoute (the local gateway accepted an invalid key).
- The exact error shape for an oversized prompt ("context exceeded") through a combo.
- The `X-OmniRoute-*` headers when streaming a long response mid-failover.
- Behaviour on OmniRoute versions other than 3.8.54; the integration relies only on the OpenAI-compatible surface and
  treats every `X-OmniRoute-*` header as optional.

## Open decisions for the approver

1. **New optional package** `Sanare.Agents.OpenAICompatible` (D2) versus putting the OpenAI SDK directly in
   `Sanare.Agents`. Recommended: the separate package.
2. **Bump to Agent Framework 1.28.0 / `Microsoft.Extensions.AI` 10.11.1** now, as part of the first implementation
   change, rather than staying on 1.20.0. Recommended: bump; there is no code on 1.20.0 yet.
3. **Fail-closed on unmeterable spend** (`SNR-LLM-007`) versus continuing and warning. Recommended: fail closed,
   since DR-012 is a spend cap.
4. **Between-attempt budget re-check** with an accepted one-call overshoot, versus a hard per-run cost cap in addition.
   Recommended: re-check only; a per-run cap can be added later without changing this contract.
