# Development

How to set up, run and contribute to Sanare. Work to be done is tracked in this
repository's GitHub issues, not in this file.

## Prerequisites

- .NET SDK 11.0 (pinned in [global.json](global.json), rolls forward to the
  latest feature band).
- To run the sample and the live browser test: a running OmniRoute gateway,
  the [agent-browser](https://agent-browser.dev) CLI on `PATH`
  (`npm i -g agent-browser`), and at least one browser: a CloakBrowser license
  key in `CLOAKBROWSER_LICENSE_KEY` (free key at <https://cloakbrowser.dev/free>,
  one browser at a time) or [Scrapling](https://github.com/D4Vinci/Scrapling)'s
  Chromium (`pip install "scrapling[fetchers]"` then `scrapling install`, no
  license and no instance limit). The sample's build downloads the GitHub
  Copilot CLI, and CloakBrowser downloads its Chromium build on first launch.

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
| `SANARE_BROWSER` | `auto` | Browser for the sample: `auto`, `cloakbrowser` or `scrapling`. |
| `SANARE_SCRAPLING_PYTHON` | `python` (`python3` off Windows) | Python with Scrapling installed, used to locate its Chromium. |
| `SCRAPLING_EXECUTABLE_PATH` | unset | Chromium to launch for the Scrapling backend, skipping the Python lookup. |

Browsing uses a Chromium launched with a DevTools port, and the agent-browser
CLI attached to it as an MCP server. Two backends implement `IBrowserSession`:
`CloakBrowserSession` runs [CloakBrowser](https://cloakbrowser.dev) (stealth
Chromium, one session at a time on the free tier), and
`ScraplingBrowserSession` runs the Patchright Chromium that Scrapling installs,
with Scrapling's stealth launch flags and a throwaway profile, so any number
can run side by side. `BrowserLauncher.LaunchAsync` picks one: with
`BrowserBackend.Auto` it tries CloakBrowser when a license key is set and
falls back to Scrapling when the key is missing or the launch fails. Python
code can share a Scrapling-backed browser through
`RemoteSession(cdp_url=session.CdpEndpoint)`, and the agent-browser CLI can
attach by hand with `agent-browser connect <CdpPort>`. `CopilotAgentFactory` registers that server and approves only its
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
the Scrapling tests (several browsers at once, `agent-browser connect`,
`RemoteSession` and an agent run) skip when Scrapling's Chromium is not
installed.

## Contributing

Use [Conventional Commits](https://www.conventionalcommits.org/en/v1.0.0/) for
every commit message and pull request title. Open an issue before starting
substantial work.
