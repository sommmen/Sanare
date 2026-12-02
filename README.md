# Sanare

A schema-driven .NET scraping library.

Sanare is being rebuilt feature by feature, starting small. The repository
currently holds the baseline: the `Sanare.Core` library, which creates
Microsoft Agent Framework agents on the GitHub Copilot harness with completions
routed through an OmniRoute gateway and browsing through CloakBrowser or Scrapling's Chromium and
agent-browser, a sample console app that asks such an agent for a web page
title, and unit and integration test projects.
The original product idea is kept in [docs/draft.md](docs/draft.md) as
background, not as a specification.

## Projects

| Project | Purpose |
| --- | --- |
| [`src/Sanare.Core`](src/Sanare.Core) | The library: Copilot-harness agents routed through OmniRoute. |
| [`samples/Sanare.Sample`](samples/Sanare.Sample) | Console app that asks an agent to open a web page and report its title. |
| [`tests/Sanare.Core.Tests.Unit`](tests/Sanare.Core.Tests.Unit) | Fast, isolated unit tests. |
| [`tests/Sanare.Core.Tests.Integration`](tests/Sanare.Core.Tests.Integration) | Tests that exercise real I/O and component wiring. |

## Getting started

See [DEVELOPMENT.md](DEVELOPMENT.md) for prerequisites, build and test
commands.

## License

[MIT](LICENSE)
