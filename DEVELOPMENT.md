# Development

How to set up, run and contribute to Sanare. Work to be done is tracked in this
repository's GitHub issues, not in this file.

## Prerequisites

- .NET SDK 11.0 (pinned in [global.json](global.json), rolls forward to the
  latest feature band).
- To run the sample and the live browser test: a running OmniRoute gateway,
  the [agent-browser](https://agent-browser.dev) CLI on `PATH`
  (`npm i -g agent-browser`), and a CloakBrowser license key in
  `CLOAKBROWSER_LICENSE_KEY` (free key at <https://cloakbrowser.dev/free>). The
  sample's build downloads the GitHub Copilot CLI, and CloakBrowser downloads
  its Chromium build on first launch.

## Setup

```powershell
git clone https://github.com/sommmen/Sanare.git
cd Sanare
dotnet restore Sanare.slnx
```

## Build and test

```powershell
dotnet build Sanare.slnx
dotnet test Sanare.slnx                                   # all tests
dotnet test --solution Sanare.Tests.Unit.slnf             # unit tests only
dotnet test --solution Sanare.Tests.Integration.slnf      # integration tests only
dotnet format Sanare.slnx --verify-no-changes             # formatting gate (CI)
dotnet run --project samples/Sanare.Sample                # run the sample
```

Tests use xUnit v3 on Microsoft.Testing.Platform (selected in `global.json`).
Build output goes to the git-ignored `.a/` folder; delete it for a clean
build. Package versions are managed centrally in
[Directory.Packages.props](Directory.Packages.props) and versioning is
handled by Nerdbank.GitVersioning ([version.json](version.json)).
`TreatWarningsAsErrors` and `EnforceCodeStyleInBuild` are on, so analyzer and
style warnings fail the build.

## Agents and OmniRoute

`Sanare.Core` runs Microsoft Agent Framework agents inside the GitHub Copilot
harness (`Microsoft.Agents.AI.GitHub.Copilot`), with completions routed to an
OpenAI-compatible OmniRoute gateway rather than Copilot's backend. Configure it
through environment variables:

| Variable | Default | Purpose |
| --- | --- | --- |
| `SANARE_MODEL_BASE_URL` | `http://127.0.0.1:20128/v1` | OmniRoute's OpenAI-compatible endpoint. |
| `SANARE_MODEL` | `daily-coding` | OmniRoute model alias to request. |
| `OMNIROUTE_API_KEY` | unset | Gateway credential, if the gateway requires one. |
| `CLOAKBROWSER_LICENSE_KEY` | unset | CloakBrowser license key; the free tier allows one browser at a time. |

Browsing uses [CloakBrowser](https://cloakbrowser.dev) (stealth Chromium)
launched with a DevTools port, and the agent-browser CLI attached to it as an
MCP server. `CopilotAgentFactory` registers that server and approves only its
tool calls; the harness's built-in shell and file tools are rejected.

`WebPageExtractor` fills a schema type from a page: the agent opens it with
agent-browser and submits the result through a host tool whose parameters are
the schema's JSON Schema, so the result arrives typed and is deserialized
against the same contract. Schema properties are always nullable, and the agent
leaves a field `null` when the page does not show it. The sample extracts its
`WebPageInfo` schema (strings, numbers, booleans) from <https://example.com>,
or from a URL passed as the first argument, and prints the filled object.
## Rate limiting

Every page navigation is paced per host so Sanare does not hammer a site or get
banned. `HostRateLimiter` (`src/Sanare.Core/Throttling`) keeps one schedule
per host (host plus non-default port): consecutive requests are spaced by
`MinDelay` (2 s) plus random `Jitter` (up to 1 s), and a 429, 403 or 5xx
response pauses the host with exponential backoff (5 s, 10 s, 20 s, ... up to
5 minutes, plus jitter), or for longer when the server's `Retry-After` asks
for it. Any other response resets the backoff. Tune it with
`RateLimitOptions`.

The browser has two drivers that work differently: Playwright code in this
process, and the agent's agent-browser MCP server, a separate process attached
over CDP whose requests Sanare never sees directly. Both are covered by one
mechanism, `BrowserThrottle`, which `CloakBrowserSession` attaches on launch:
it enables CDP request interception (`Fetch.enable`) on the browser target,
so every document request from any client, any tab, is paused inside Chromium
before it leaves.

- A request is held until its host's next turn, then released.
- When the host is backing off for longer than `MaxHold` (20 s), the request is
  answered locally with a 429 page carrying `Retry-After`; the site is not
  contacted, and agent-browser does not time out waiting.
- Every document response is reported to the limiter, so a 429 seen by the
  agent also pauses Playwright, and the other way round.

Retrying is surface-specific. Playwright code calls
`BrowserThrottle.GotoAsync(page, url)`, which waits out the backoff and retries
429/403/5xx up to `MaxRetries` (4) times. The agent is instructed to wait the
advised time with agent-browser's `wait` tool before reopening a failed page,
at most three times; the throttle enforces the pause whether or not it
complies. Subresources (scripts, images, XHR) are not paced, and Playwright's
own `RouteAsync` should not be combined with the throttle, since both use
interception.

The throttle's integration tests launch Playwright's Chromium (no CloakBrowser
license needed) against a loopback site that scripts statuses and records when
each request arrived, and drive it from both Playwright and the agent-browser
CLI. Install the browser once with
`pwsh .a/bin/Sanare.Core.Tests.Integration/debug/playwright.ps1 install chromium`;
the agent-browser tests skip when the CLI is not on `PATH`.

## Integration tests

The integration tests talk to the OmniRoute gateway on this machine (the same
`SANARE_MODEL_BASE_URL`/`SANARE_MODEL` settings) and run real chat round trips:
a sum, appended instructions, multi-turn memory within a session, several
agents sharing one runtime, and schema extraction from a local page with random
values. They skip when the gateway does not answer, as in
CI, and the browser test also skips without `CLOAKBROWSER_LICENSE_KEY`.

## Contributing

Use [Conventional Commits](https://www.conventionalcommits.org/en/v1.0.0/) for
every commit message and pull request title. Open an issue before starting
substantial work.
