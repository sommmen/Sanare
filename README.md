# Sanare

A schema-driven .NET scraping library.

Sanare is being rebuilt feature by feature, starting small. The repository
currently holds the baseline: the `Sanare.Core` library, which creates
Microsoft Agent Framework agents on the GitHub Copilot harness with completions
routed through an OmniRoute gateway and browsing through CloakBrowser, Scrapling's
Chromium or Camoufox and agent-browser, scripted extraction where an agent writes
a Playwright scraper once, commits it to a local git repository, and later runs
only run the committed script, a sample console app that demonstrates it, and
unit and integration test projects.
The original product idea is kept in [docs/draft.md](docs/draft.md) as
background, not as a specification.

## Projects

| Project | Purpose |
| --- | --- |
| [`src/Sanare.Core`](src/Sanare.Core) | The library: Copilot-harness agents routed through OmniRoute. |
| [`samples/Sanare.Sample`](samples/Sanare.Sample) | Console app with a sub-command per use case: a single page, a paginated listing, a batch, a schedule, a page template, choosing a browser, a browsing agent and the script store. See [samples/README.md](samples/README.md). |
| [`tests/Sanare.Core.Tests.Unit`](tests/Sanare.Core.Tests.Unit) | Fast, isolated unit tests. |
| [`tests/Sanare.Core.Tests.Integration`](tests/Sanare.Core.Tests.Integration) | Tests that exercise real I/O and component wiring. |

## Getting started

See [DEVELOPMENT.md](DEVELOPMENT.md) for prerequisites, build and test
commands.

## License

[MIT](LICENSE)
