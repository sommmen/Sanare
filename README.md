# Sanare

A self-healing .NET scraper library powered by the Microsoft Agent Framework.

Sanare extracts data from a web page into a schema you define. Unlike a
hand-written Playwright scraper, an agent writes the script for you: it browses
the page once, commits a Playwright script to a local git repository, and every
later run executes only that committed script with no model call. When a site
changes and the script stops matching the schema, the agent repairs it.

**Status:** unreleased, `0.0-alpha` ([version.json](version.json)). Sanare is
being rebuilt feature by feature, so public APIs will change and there is no
NuGet package yet.

## Quickstart

From a fresh clone with the .NET SDK 11.0 installed (pinned in
[global.json](global.json)):

```powershell
git clone https://github.com/sommmen/Sanare.git
cd Sanare
dotnet run --project samples/Sanare.Sample -- browser
```

The `browser` command starts a browser backend and calls no model. It prints
which backend launched and why the others were skipped; the port differs per run:

```console
Launched CloakBrowser: CloakBrowserSession, Cdp, http://127.0.0.1:58371/
Not tried because CloakBrowser started: Scrapling, Camoufox
Scripted extraction works with this browser.
```

`dotnet run --project samples/Sanare.Sample -- --help` lists the other
sub-commands, such as `single`, `pages`, `batch` and `schedule`. With an
OmniRoute gateway running, `single` has an agent write the script on the first
run and reuses it afterwards. See [samples/README.md](samples/README.md) for
every command and its requirements.

## Requirements

- .NET SDK 11.0.
- A browser backend: Python 3.10+ on `PATH` (Scrapling and Camoufox), a
  CloakBrowser license key in `CLOAKBROWSER_LICENSE_KEY`, or a browser already
  serving CDP or WebDriver BiDi in `SANARE_BROWSER_ENDPOINT`.
- For script authoring: a running OmniRoute gateway, and Node.js with `pnpm` on
  `PATH` for agent-browser.

Sanare installs and updates its browser tooling (Scrapling, Camoufox,
agent-browser) itself on first use. [DEVELOPMENT.md](DEVELOPMENT.md) has the
known-good versions and every environment variable.

## Limitations

- Script authoring needs the OmniRoute gateway and the GitHub Copilot harness;
  there is no other model backend.
- Only the JSON Schema keywords listed in
  [docs/extraction-schemas.md](docs/extraction-schemas.md) are supported.
- Every run of a page still needs a real browser backend; there is no HTTP-only mode.

## Projects

| Project | Purpose |
| --- | --- |
| [`src/Sanare.Core`](src/Sanare.Core) | The library: Copilot-harness agents routed through OmniRoute, pluggable browser backends, per-host rate limiting, scripted extraction with a git-backed script store and extraction health. |
| [`src/Sanare.ScriptHost`](src/Sanare.ScriptHost) | The out-of-process host that compiles and runs one extraction script per process. |
| [`samples/Sanare.Sample`](samples/Sanare.Sample) | Console app with a sub-command per use case: a single page, a paginated listing, a batch, a schedule, a page template, choosing a browser, a browsing agent and the script store. See [samples/README.md](samples/README.md). |
| [`tests/Sanare.Core.Tests.Unit`](tests/Sanare.Core.Tests.Unit) | Fast, isolated unit tests. |
| [`tests/Sanare.Core.Tests.Integration`](tests/Sanare.Core.Tests.Integration) | Tests that exercise real I/O and component wiring. |

## Where next

- [DEVELOPMENT.md](DEVELOPMENT.md): prerequisites, build and test commands.
- [docs/extraction-schemas.md](docs/extraction-schemas.md) and
  [docs/extraction-health.md](docs/extraction-health.md): schemas, decay detection, the per-host health report (`store health`) and opt-in health sync between machines (`store sync --sync-health`).
- [docs/agent-sessions.md](docs/agent-sessions.md): open the script repository and follow the agent session behind each commit.
- [docs/draft.md](docs/draft.md): the original product idea, background only, not a specification.

## License

The source is licensed under [Apache-2.0](LICENSE). Official binaries are covered by the
[Open Source Maintenance Fee EULA](OSMFEULA.txt).
