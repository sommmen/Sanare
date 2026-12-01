# Sanare

A schema-driven .NET scraping library.

Sanare is being rebuilt feature by feature, starting small. The repository
currently holds the baseline: the `Sanare.Core` library, a sample console app
that consumes it, and empty unit and integration test projects ready to fill.
The original product idea is kept in [docs/draft.md](docs/draft.md) as
background, not as a specification.

## Projects

| Project | Purpose |
| --- | --- |
| [`src/Sanare.Core`](src/Sanare.Core) | The library. |
| [`samples/Sanare.Sample`](samples/Sanare.Sample) | Console app consuming the library. |
| [`tests/Sanare.Core.Tests.Unit`](tests/Sanare.Core.Tests.Unit) | Fast, isolated unit tests. |
| [`tests/Sanare.Core.Tests.Integration`](tests/Sanare.Core.Tests.Integration) | Tests that exercise real I/O and component wiring. |

## Getting started

See [DEVELOPMENT.md](DEVELOPMENT.md) for prerequisites, build and test
commands.

## License

[MIT](LICENSE)
