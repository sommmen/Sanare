# Development

How to set up, run and contribute to Sanare. Work to be done is tracked in this
repository's GitHub issues, not in this file.

## Prerequisites

- .NET SDK 11.0 (pinned in [global.json](global.json), rolls forward to the
  latest feature band).
- To run the sample and the live browser test: a running OmniRoute gateway,
  the [agent-browser](https://agent-browser.dev) CLI on `PATH`
  (`npm i -g agent-browser`), and at least one browser backend:
  - CloakBrowser: a license key in `CLOAKBROWSER_LICENSE_KEY` (free key at
    <https://cloakbrowser.dev/free>, one browser at a time). It downloads its
    Chromium build on first launch.
  - [Scrapling](https://github.com/D4Vinci/Scrapling)'s Chromium:
    `pip install "scrapling[fetchers]"` then `scrapling install`.
  - [Camoufox](https://camoufox.com) (Firefox): `pip install "camoufox[geoip]"`
    then `python -m camoufox fetch`.
  - Any browser already serving CDP or WebDriver BiDi, such as
    [Lightpanda](https://lightpanda.io) in WSL
    (`lightpanda serve --port 9260`), set in `SANARE_BROWSER_ENDPOINT`.

  The sample's build downloads the GitHub Copilot CLI.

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
| `SANARE_BROWSER` | `auto` | Backends the sample tries in order, comma-separated from `cloakbrowser`, `scrapling`, `camoufox` and `external`; `auto` is `cloakbrowser,scrapling,camoufox`. |
| `SANARE_BROWSER_ENDPOINT` | unset | Port or `http://`/`ws://` endpoint of an already running browser for the `external` backend. |
| `SANARE_PYTHON` | `python` (`python3` off Windows) | Python with Scrapling and/or Camoufox installed, used to locate their browsers. |
| `SCRAPLING_EXECUTABLE_PATH` | unset | Chromium to launch for the Scrapling backend, skipping the Python lookup. |

Browsing runs a browser with a remote-control endpoint and attaches the
agent-browser CLI to it as an MCP server. Each backend implements
`IBrowserSession`, which exposes the endpoint and its `Protocol` (CDP or
WebDriver BiDi):

| Backend | Engine | Protocol | Limits |
| --- | --- | --- | --- |
| `CloakBrowserSession` | [CloakBrowser](https://cloakbrowser.dev) stealth Chromium | CDP | License key; free tier one session at a time |
| `ScraplingBrowserSession` | Scrapling's Patchright Chromium with its stealth flags | CDP | None |
| `CamoufoxBrowserSession` | Camoufox stealth Firefox, fresh fingerprint per launch | WebDriver BiDi | None |
| `ExternalBrowserSession` | Whatever runs at `SANARE_BROWSER_ENDPOINT`, for example Lightpanda (fast, not stealthy) | CDP or BiDi | Not started or stopped by Sanare |

`BrowserLauncher.LaunchAsync` tries backends in order and returns the first
that starts. The default order is CloakBrowser, then Scrapling, then Camoufox:
it skips CloakBrowser without a license key and moves on when a backend is
missing or fails to start, for example because the free CloakBrowser session
is taken. Pass your own order, or set `SANARE_BROWSER`, to mix and match
backends; `LaunchAsync(BrowserBackend)` launches exactly one. Scrapling and
Camoufox use throwaway profiles, so any number can run side by side.
CDP endpoints also work with Playwright's `connect_over_cdp`, Scrapling's
`RemoteSession(cdp_url=session.Endpoint)` and `agent-browser connect <port>`.
Camoufox's endpoint is a `ws://...session?devtools=<port>` URL for
agent-browser's `--cdp`; Playwright drives Camoufox only through its own Python
package. `CopilotAgentFactory` registers that server and approves only its
tool calls; the harness's built-in shell and file tools are rejected.

`WebPageExtractor` fills a schema type from a page: the agent opens it with
agent-browser and submits the result through a host tool whose parameters are
the schema's JSON Schema, so the result arrives typed and is deserialized
against the same contract. Schema properties are always nullable, and the agent
leaves a field `null` when the page does not show it. The sample extracts its
`WebPageInfo` schema (strings, numbers, booleans) from <https://example.com>,
or from a URL passed as the first argument, and prints the filled object.
The integration tests talk to the OmniRoute gateway on this machine (the same
`SANARE_MODEL_BASE_URL`/`SANARE_MODEL` settings) and run real chat round trips:
a sum, appended instructions, multi-turn memory within a session, several
agents sharing one runtime, and schema extraction from a local page with random
values. They skip when the gateway does not answer, as in
CI. The CloakBrowser test also skips without `CLOAKBROWSER_LICENSE_KEY`, and
the Scrapling and Camoufox tests (several browsers at once, agent-browser
attaching, Scrapling's `RemoteSession`, and an agent run per backend) skip
when that browser is not installed.

## Contributing

Use [Conventional Commits](https://www.conventionalcommits.org/en/v1.0.0/) for
every commit message and pull request title. Open an issue before starting
substantial work.
