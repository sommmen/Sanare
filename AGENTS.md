# Repository guidance

## Overview

Sanare is a schema-driven .NET scraping library, being rebuilt incrementally
from simple features rather than from an up-front specification. Today it is a
baseline on .NET 11: `Sanare.Core` creates Microsoft Agent Framework agents on
the GitHub Copilot harness with completions routed through an OmniRoute
gateway and lets them browse through CloakBrowser, Scrapling's Chromium or
Camoufox and agent-browser, a sample console app has an agent write a
Playwright scraper for a schema and reruns it, and unit and integration test
projects cover it. [docs/draft.md](docs/draft.md) holds
the original product idea for background only; do not treat it as a spec.
Build and test commands are in [DEVELOPMENT.md](DEVELOPMENT.md).

## Project structure

- `src/Sanare.Core/` — the library; `Agents/` holds the Copilot harness and OmniRoute wiring, `Browser/` the pluggable browser backends (CloakBrowser, Scrapling, Camoufox, external), the opt-in `BrowserPool` that reuses a running browser, the agent-browser integration, and `Browser/Tooling/` the Renovate-pinned tool versions that `BrowserTooling` installs and auto-updates, `Extraction/` schema helpers, `Scripting/` agent-written Playwright scripts, their runner and the local git repository that stores them, and `Scripting/Health/` the per-script extraction health kept outside that repository, `Throttling/` per-host rate limiting and backoff (applied to the browser by `Browser/BrowserThrottle`).
- `src/Sanare.ScriptHost/` — the out-of-process host that compiles and runs one extraction script per process (it also holds the `Http` global, including `PdfTextReader` behind `GetPdfTextAsync`); `PlaywrightScriptRunner` starts and kills it.
- `samples/Sanare.Sample/` — console app demonstrating scripted extraction with the `WebPageInfo` schema or a JSON Schema file.
- `tests/Sanare.Core.Tests.Unit/` — fast, isolated unit tests.
- `tests/Sanare.Core.Tests.Integration/` — tests with real I/O and wiring.
- `Sanare.slnx` — the solution; `Sanare.Tests.Unit.slnf` and
  `Sanare.Tests.Integration.slnf` filter it per test kind.
- `Directory.Build.props` / `Directory.Packages.props` — shared build settings
  and central package versions.
- `docs/` — the original draft, Renovate notes, the supported extraction schema keywords and extraction health.

Build output goes to the git-ignored `.a/` folder (`UseArtifactsOutput`);
delete it for a clean build.

## Node tooling

Use `pnpm` and `pnpm dlx`, never `npm` or `npx`, in scripts, CI workflows, docs and
code that start Node tooling; the user-wide pnpm instruction has the full rule. The
agent-browser install in `BrowserTooling` and CI is the current user.

## Commit conventions

Use [Conventional Commits](https://www.conventionalcommits.org/en/v1.0.0/) for
every commit message and pull request title: `<type>[optional scope]: <description>`.
Types: `build`, `chore`, `ci`, `docs`, `feat`, `fix`, `perf`, `refactor`,
`revert`, `style`, `test`. Mark a breaking change with `!` after the type or
scope, or a `BREAKING CHANGE:` footer.

<!-- comment-policy:begin - managed by the comment-policy skill, edit it there -->

## Code comments

Default to writing no comment. A comment has to earn its place; most of the
time its absence is the correct outcome. Well-named identifiers and small
functions already carry the *what*, so a comment is only worth its maintenance
cost when it carries a *why* that the code genuinely cannot.

Write a comment only when the reason behind the code is non-obvious and a
competent reader could otherwise break it:

- A hidden external constraint, such as an API that rejects a correctly-cased
  header.
- A subtle ordering requirement or invariant that nothing in the signature
  implies.
- A deliberate workaround for a specific bug, platform quirk, or spec defect.
  Name the thing being worked around.
- Behaviour that would read as a mistake to someone who does not know the
  constraint.

Keep it to one line, two at the absolute most. Never a paragraph, never a
multi-line banner.

Do not write:

- Restatements of what the code already says (`// increment the counter`).
- Change narration or history (`// added for bug 123`, `// was previously
  Foo`). That belongs in the commit message and rots in the source.
- Section headers inside a function body (`// --- validation ---`). A function
  that needs signposting needs splitting.
- Restatements of a type annotation or signature.
- `TODO` or `FIXME` markers with no tracked issue and no owner. Fix it or file
  it.
- Commented-out code. Delete it; version control remembers.

Doc comments on public API surfaces (XML docs, JSDoc, docstrings) are a
separate concern, and this rule does not suppress them where the language or
project convention expects them. The same discipline applies to their bodies.

When editing existing code, redundant comments adjacent to the change are fair
game to delete. Do not turn that into a comment-stripping sweep of files the
change does not touch.

An explicit request for more comments overrides all of the above.

<!-- comment-policy:end -->
