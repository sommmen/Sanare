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

### Scripted extraction

An agent writes a scraper once; after that, data is gathered by running the
script, with no model tokens spent.

1. `ScriptedExtractor.ExtractAsync(url, schema)` looks for a stored script for
   that page and schema in `.sanare/scripts/` (git-ignored; a readable `.csx`
   plus a `.json` describing it).
2. If there is none, `ExtractionScriptAuthor` has the agent inspect the page with
   agent-browser and write a C# Playwright script. The agent tries drafts with
   the `run_script` tool and hands over the result with `submit_script`, which
   runs it once more and accepts it only if its output matches the schema.
3. `PlaywrightScriptRunner` runs the script in CloakBrowser (Roslyn scripting,
   globals `Page`, `Url`, `CancellationToken`) and checks its JSON output against
   the schema.
4. A script counts as broken when it fails to compile, throws, times out,
   returns output that does not match the schema, returns nothing at all, or
   leaves empty a field it filled when it was written. A broken script is
   rewritten by the agent once (`ExtractionSource.Repaired`); set
   `RepairBrokenScripts = false` to get a `ScriptBrokenException` instead.

The schema is generic: a C# type (`ExtractAsync<T>`) or any JSON Schema
document (`ExtractAsync(url, JsonElement)`). Fields are always nullable, and a
script returns `null` for anything the page does not show. Scripts run
in-process with full trust, so only run scripts this application wrote or a
person reviewed.

The sample takes an optional URL, `--schema <file.schema.json>` and
`--runs <n>`. Without `--schema` it uses the `WebPageInfo` record. The first run
writes the script; later runs, including in new processes, only run it:

```powershell
dotnet run --project samples/Sanare.Sample
dotnet run --project samples/Sanare.Sample -- https://www.iana.org/help/example-domains --schema samples/Sanare.Sample/Schemas/page-outline.schema.json
```

Delete a file in `.sanare/scripts/` to make the agent write that script again.
The integration tests talk to the OmniRoute gateway on this machine (the same
`SANARE_MODEL_BASE_URL`/`SANARE_MODEL` settings) and run real chat round trips:
a sum, appended instructions, multi-turn memory within a session, several
agents sharing one runtime, and scripted extraction (write once, run the script with
the gateway switched off, repair after a redesign) on a local page with random
values. They skip when the gateway does not answer, as in
CI. The CloakBrowser test also skips without `CLOAKBROWSER_LICENSE_KEY`, and
the Scrapling tests (several browsers at once, `agent-browser connect`,
`RemoteSession` and an agent run) skip when Scrapling's Chromium is not
installed.

## Contributing

Use [Conventional Commits](https://www.conventionalcommits.org/en/v1.0.0/) for
every commit message and pull request title. Open an issue before starting
substantial work.
