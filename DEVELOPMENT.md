# Development

How to set up, run and contribute to Sanare. Work to be done is tracked in this
repository's GitHub issues, not in this file.

## Prerequisites

- .NET SDK 11.0 (pinned in [global.json](global.json), rolls forward to the
  latest feature band).
- To run the sample and the live browser tests: a running OmniRoute gateway,
  Node.js with `pnpm` on `PATH` (for [agent-browser](https://agent-browser.dev)),
  and Python 3.10+ on `PATH` (for Scrapling and Camoufox; without one, Sanare
  downloads a pinned [uv](https://docs.astral.sh/uv/) and a managed Python 3.12,
  see [Python without a system Python](#python-without-a-system-python)). Sanare
  installs and updates the browser tooling itself (see [Browser tooling](#browser-tooling));
  nothing needs installing by hand. Known to work: Python 3.12 (the lock files
  resolve for 3.10 and up), Node.js 24 and pnpm 12, which CI also uses. Optional extras:
  - CloakBrowser: a license key in `CLOAKBROWSER_LICENSE_KEY` (free key at
    <https://cloakbrowser.dev/free>, one browser at a time).
  - Any browser already serving CDP or WebDriver BiDi, such as
    [Lightpanda](https://lightpanda.io) in WSL
    (`lightpanda serve --port 9260`), set in `SANARE_BROWSER_ENDPOINT`.
  - [Lightpanda](https://lightpanda.io) on Linux or macOS: the opt-in `lightpanda`
    backend downloads it itself (see [Lightpanda](#lightpanda)); there is no Windows build.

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
dotnet run --project samples/Sanare.Sample -- --help      # list the sample commands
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
| `SANARE_BROWSER` | `auto` | Backends the sample and `BrowserLauncher.OrderFromEnvironment` try in order, comma-separated from `cloakbrowser`, `scrapling`, `camoufox`, `lightpanda` and `external`; `auto` is `cloakbrowser,scrapling,camoufox` (`lightpanda` is opt-in and never part of it). |
| `SANARE_BROWSER_ENDPOINT` | unset | Port or `http://`/`ws://` endpoint of an already running browser for the `external` backend. |
| `SANARE_LIGHTPANDA_PATH` | unset | A Lightpanda executable, or a wrapper that starts one, for the `lightpanda` backend instead of the pinned download (see [Lightpanda](#lightpanda)). |
| `SANARE_LIGHTPANDA_MIRROR` | `https://github.com/lightpanda-io/browser/releases/download` | Base URL the pinned Lightpanda binary is downloaded from, as `<base>/<version>/lightpanda-<arch>-<os>`; the pinned SHA-256 still applies. |
| `SANARE_PYTHON` | `python` (`python3` off Windows) | Python 3.10+ used to create the managed Scrapling and Camoufox environments; when unset, a `python` or `python3` on `PATH` is used if it reports 3.10 or newer, else uv creates them (see [Python without a system Python](#python-without-a-system-python)). |
| `SANARE_UV` | unset | An existing `uv` executable used instead of the pinned download when no suitable Python is found. |
| `SANARE_UV_MIRROR` | `https://github.com/astral-sh/uv/releases/download` | Base URL the pinned uv archive is downloaded from, as `<base>/<version>/uv-<target>.<zip\|tar.gz>`; the pinned SHA-256 still applies. |
| `SANARE_BROWSER_NO_SANDBOX` | unset | Scrapling's Chromium keeps its sandbox unless it cannot work (running as root, in a container, or user namespaces blocked, as on Ubuntu 23.10+ with AppArmor). `1` forces `--no-sandbox`, `0` forces the sandbox on. |
| `SANARE_TOOLS_DIR` | `%LOCALAPPDATA%\Sanare\tools` (`~/.local/share/Sanare/tools` off Windows) | Where Sanare installs the browser tooling. |
| `CLOAKBROWSER_VERSION` | unset | Exact CloakBrowser build to launch; a launch running another build fails (see [Reproducible CloakBrowser build](#reproducible-cloakbrowser-build)). |
| `CAMOUFOX_EXECUTABLE_PATH` | unset | A pre-seeded Camoufox build; Sanare skips `camoufox fetch` (see [Mirrors and offline installs](#mirrors-and-offline-installs)). |
| `SCRAPLING_EXECUTABLE_PATH` | unset | Chromium to launch for the Scrapling backend instead of the managed one. |

Browsing runs a browser with a remote-control endpoint and attaches the
agent-browser CLI to it as an MCP server. Each backend implements
`IBrowserSession`, which exposes the endpoint and its `Protocol` (CDP or
WebDriver BiDi):

| Backend | Engine | Protocol | Limits |
| --- | --- | --- | --- |
| `CloakBrowserSession` | [CloakBrowser](https://cloakbrowser.dev) stealth Chromium | CDP | License key; free tier one session at a time |
| `ScraplingBrowserSession` | Scrapling's Patchright Chromium with its stealth flags | CDP | None |
| `CamoufoxBrowserSession` | Camoufox stealth Firefox, fresh fingerprint per launch | WebDriver BiDi | None |
| `LightpandaBrowserSession` | [Lightpanda](https://lightpanda.io) `serve`, a fast headless browser without a rendering engine (opt-in, not stealthy) | CDP | No Windows build; see [Lightpanda](#lightpanda) |
| `ExternalBrowserSession` | Whatever runs at `SANARE_BROWSER_ENDPOINT`, for example Lightpanda in WSL (fast, not stealthy) | CDP or BiDi | Not started or stopped by Sanare |

`BrowserLauncher.LaunchAsync` tries backends in order and returns the first
that starts. The default order is CloakBrowser, then Scrapling, then Camoufox:
it skips CloakBrowser without a license key and moves on when a backend is
missing or fails to start, for example because the free CloakBrowser session
is taken. When every backend failed and CloakBrowser's failure was a taken seat,
which a browser that has just closed still holds briefly, it tries the whole order
again for up to 45 seconds (BrowserLauncher.SeatRetryTimeout). Pass your own order, or set `SANARE_BROWSER`, to mix and match
backends; `LaunchAsync(BrowserBackend)` launches exactly one, and
`CloakBrowserSession.LaunchAsync` retries a taken seat itself for up to 45 seconds
(`seatRetryTimeout`, `TimeSpan.Zero` to fail at once) before it throws the license error.
`EscalatingScriptRunner` builds on the same order for scripted extraction: when a run ends on a
challenge page, it repeats the run on the next backend of the order (see
[Escalating to a stealthier backend](#escalating-to-a-stealthier-backend)).
Each CloakBrowser launch traces the Chromium build it runs (`CloakBrowserSession.BrowserVersion`). Scrapling and
Camoufox use throwaway profiles, so any number can run side by side.
CDP endpoints also work with Playwright's `connect_over_cdp`, Scrapling's
`RemoteSession(cdp_url=session.Endpoint)` and `agent-browser connect <port>`.
Camoufox's endpoint is a `ws://...session?devtools=<port>` URL for
agent-browser's `--cdp`; Playwright cannot attach to it, so extraction scripts
launch their own Camoufox instead (see Scripted extraction). `CopilotAgentFactory` registers that server and approves only its
tool calls; the harness's built-in shell and file tools are rejected.

### Scripted extraction

An agent writes a scraper once; after that, data is gathered by running the
script, with no model tokens spent.

1. `ScriptedExtractor.ExtractAsync(url, schema)` looks for a script for that
   page and schema in `ScriptStore`, a local git repository at
   `.sanare/scripts/` (ignored by this repository's git). Each script is a
   readable `.csx` plus a `.json` describing it, and is read from the latest
   commit, so uncommitted edits in the working tree never run.
2. If there is none, `ExtractionScriptAuthor` has the agent inspect the page with
   agent-browser and write a C# Playwright script. The agent tries drafts with
   the `run_script` tool and hands over the result with `submit_script`, which
   runs it once more and accepts it only if its output matches the schema.
3. `PlaywrightScriptRunner` starts a `Sanare.ScriptHost` process, which attaches
   Playwright to the browser session over CDP and runs the script there (Roslyn
   scripting, globals `Page`, `Url`, `CancellationToken` and `Http`); the runner then checks
   its JSON output against the schema. Playwright cannot attach to Camoufox
   (WebDriver BiDi), so for a `CamoufoxBrowserSession` the host instead launches a
   second Camoufox through Playwright's Firefox launcher, with the session's
   build, fingerprint settings and throttle extension, so script navigations
   share the session's rate limiter (the host waits for the extension to
   acknowledge a handshake before the script runs, because Firefox starts it only
   once the first page exists). Each run pays that launch and wait (several
   seconds) and gets a fresh fingerprint. A BiDi `ExternalBrowserSession` is refused
   with an error naming the backends that work.
4. A script counts as broken when it fails to compile, throws, times out,
   returns output that does not match the schema, returns nothing at all, or
   leaves empty a field the schema requires. A broken script is
   rewritten by the agent once (`ExtractionSource.Repaired`), which is given the
   broken script and the failure and asked to patch it; one that only threw
   or timed out is run once more first, in case that was a passing hiccup. Set
   `RepairBrokenScripts = false` to get a `ScriptBrokenException` instead. A
   script that still returns data but fills a field far less often than it used
   to (health `Decayed`, see [docs/extraction-health.md](docs/extraction-health.md))
   is rewritten on the next extraction, and the rewrite must fill the decayed
   fields again on a reference page where they were last filled. Both kinds of
   rewrite are governed by `ScriptedExtractor.RepairPolicy`
   (`ScriptRepairPolicy`): a script is rewritten at most `MaxRewrites` times
   (default 3) per `RewriteWindow` (default one day), shared by both kinds;
   past that a break is thrown instead of calling the model again and a decay
   is only reported. `RepairOnDecay`, `RepairDelay` and `ShouldRepair` defer
   or veto decay repairs and never apply to a hard break. `ScriptedExtraction.Usage` reports the model usage
   of an authoring or repair run.
5. Every new or rewritten script is one commit by `Sanare <sanare@localhost>`
   (*Add script for …* or *Rewrite script for …*, with why the old one broke in
   the body). Running a stored script commits nothing. `ScriptStore.History`,
   or `git -C .sanare/scripts log`, shows a script's revisions.
   `ScriptStore.List` enumerates the scripts and `ScriptHealthStore.GetReport` joins them with their health per
   host; `dotnet run --project samples/Sanare.Sample -- store health [--fail-on-decay]` prints it (see
   [docs/extraction-health.md](docs/extraction-health.md#reporting-on-a-whole-store)). `ScriptStore.Prune` also deletes
   the health file of each script it removes. With a remote, `ScriptStore.Sync` merges and pushes the script
   branch; with `ScriptStore.SyncHealth` (sample `store sync --sync-health`, off by default) it also shares
   health through the orphan `sanare-health` branch, one `health/<machine-id>/<script-file>.health.json` per
   machine (id in `.sanare/machine-id`), and `GetReport` unions the machines (see
   [docs/extraction-health.md](docs/extraction-health.md#sharing-health-between-machines)).

The schema is generic: a C# type (`ExtractAsync<T>`) or any JSON Schema
document (`ExtractAsync(url, JsonElement)`). Fields are always nullable, and a
script returns `null` for anything the page does not show.

A listing's pages are followed with `ScriptedExtractor.ExtractPagesAsync` and a list of URLs is extracted with `ExtractBatchAsync`; see
[docs/extraction-schemas.md](docs/extraction-schemas.md#pagination-and-batches).

Scripts never run in the host application. Each run starts a throwaway
`Sanare.ScriptHost` process with an empty working directory and an environment
stripped of everything but what .NET needs (no API keys or tokens), hands it the
browser endpoint, script and URL on standard input, and reads one JSON result
back. The process is killed with its children when the timeout passes or the
caller cancels, so a script that ignores its `CancellationToken` (a CPU loop or
a blocking call) cannot outlive the run. Because the agent writes scripts while
reading untrusted pages, `PlaywrightScriptRunner.Compile` also refuses any script
that touches an API outside an allow-list (Playwright, text, JSON, regex, LINQ,
collections and basic value types): no file, process, network, reflection or
environment access, no `dynamic`, unsafe code, `#r` or `#load`. The one network
exception is the `Http` global: `await Http.GetJsonAsync(url)` sends a GET to an
`http` or `https` URL and returns `HttpJson` (`Status`, and `Body` as a
`JsonElement`), so a schema can be filled from the JSON endpoint a page itself
uses. It goes through the browser context's Playwright request API, so the cookies
and storage the page set apply, and nothing else is reachable: no other verb, no
custom headers, no cookie access. Bodies over 2 MB fail, redirects are followed
(at most 5, each hop paced on its own host), a 2xx answer that is not JSON fails,
and a non-2xx answer is returned with an undefined `Body` unless it is a throttle
status. The call is bounded by the script's timeout and `CancellationToken`.
`ScriptGuard` still refuses `APIRequest*`, `Context` and the other request types
wholesale; only this wrapper reaches them. Extraction health and required-field
rules apply unchanged to data filled this way, and the author prompt tells the
agent to prefer a JSON endpoint seen in the page's network traffic over driving
the UI. See Rate limiting for how the calls are paced.

The same global reads a linked PDF: `await Http.GetPdfTextAsync(url)` returns `PdfText` (`Text`, and `Pages`, one string per
page). The script never sees the bytes or a path, because the download and the PDF parsing (PdfPig) both happen inside the
host. Text comes back as lines, one per row of text on the page, with the cells of a table row separated by a tab. It follows
the same rules as `GetJsonAsync` (GET, redirects of at most 5 hops each paced on its own host, throttle statuses and challenges
end the run as `ScriptFailure.Throttled`), except that the answer must be 2xx and a PDF of at most 10 MB, and a PDF without
a text layer (a scan) fails with an error saying so rather than returning empty text. `ScriptGuard` still refuses
`System.IO`, `HttpClient` and PdfPig itself, so no raw download or file API reaches a script. Docs: [Reading a linked PDF](docs/extraction-schemas.md#reading-a-linked-pdf). The host still
runs as the current user, so this limits what a script can reach and for how
long but is not an operating-system sandbox; run Sanare in a container or as a
low-privilege account where scripts must be fully contained, and only run
scripts this application wrote or a person reviewed.

The sample app has one sub-command per use case; see [samples/README.md](samples/README.md) for
how to run each. The `single` command is the flow above for an optional URL and
`--schema <file.schema.json>` (default: the `WebPageInfo` record). On the first
run the git store is empty, so the agent writes a script and it is committed;
later runs read the committed script and call no model. It prints the commit
it used and the script's history:

```powershell
dotnet run --project samples/Sanare.Sample -- single
dotnet run --project samples/Sanare.Sample -- single https://www.iana.org/help/example-domains --schema samples/Sanare.Sample/Schemas/page-outline.schema.json
```

A larger demonstration extracts every technical specification of the Lenovo Yoga
Tab Gen 2 product page (Dutch) into `tablet-specs.schema.json`: nested objects,
numbers parsed from Dutch notation, booleans read from wording, and lists such as
the 37 preinstalled apps. `--expect` compares the result with a hand-checked
`lenovo-yoga-tab-gen-2.expected.json` and lists any field that differs:

```powershell
dotnet run --project samples/Sanare.Sample -- single https://www.lenovo.com/nl/nl/p/tablets/android-tablets/yoga-tab-series/lenovo-yoga-tab-gen-2/len103y0003 --schema samples/Sanare.Sample/Schemas/tablet-specs.schema.json --expect samples/Sanare.Sample/Schemas/lenovo-yoga-tab-gen-2.expected.json
```

The first run writes the script (several minutes; the page is large and the specs
sit behind a tab), and every later run takes about ten seconds with no model.
The same schema fills Honor Benelux pages too (see [samples/comparison](samples/comparison/README.md)). The expected file reflects the page as checked on 2026-12-02, so a mismatch can
mean Lenovo changed the page rather than that extraction failed.
Call `ScriptStore.Delete` (or `git rm` the files and commit) to make the agent
write that script again; deleting the whole folder starts a fresh repository.

The store is a normal non-bare repository: open `.sanare/scripts` in VS Code or run
`git -C .sanare/scripts log --stat`. A script written by an agent has a
`Sanare-Session: <id>` line at the end of its commit message, and the run's transcript is
the JSONL file `.sanare/sessions/<id>.jsonl` (outside the repository, newest 200 kept).
[docs/agent-sessions.md](docs/agent-sessions.md) has the event format, the limits and how
to open a remote or bare clone. Set `ExtractionScriptAuthor.LoggerFactory` for `ILogger` events
(session start, end and token usage, warnings for rejected or blocked tool outcomes, debug tool
calls) and `EnableOpenTelemetry` for spans on the `Sanare` source; neither depends on the transcript.

### Offline fixture replay

`PlaywrightScriptRunner.RunOnFixtureAsync(script, new FixtureReplay(url, html, responses), schema)` runs a script
against a recorded page with no network and returns `FixtureRun(Data, AbortedRequests)`. The host answers the main
navigation to `url` (so `Page.Url` and relative links resolve as recorded) and any listed same-origin GET
`FixtureResponse` from memory, and aborts and counts every other browser request; service workers and WebSockets are
blocked and page-level routing is refused at compile time. A script that navigates elsewhere or calls `Http` fails as
`ScriptFailure.FixtureNetworkBlocked` (`blocked: no network in fixture mode`), even if it catches the error. Nothing is
paced or recorded in a limiter and no challenge is looked for. It needs a Chromium over CDP; Camoufox, Lightpanda and
BiDi browsers throw `NotSupportedException`. This is route-level isolation, not an operating-system network sandbox: no HTTP
request or WebSocket reaches the network, but connections opened without a request (`preconnect` and `dns-prefetch` hints in the
page, WebRTC) are not intercepted or counted.

### Fixture size limits

`FixtureStore` keeps captured pages of a script on disk (`.sanare/fixtures/<script-file>/`, beside `.sanare/scripts` and
outside its git repository) so a script can later be run on them without a network. A page is trimmed first: `script`,
`style`, `noscript`, `svg`, `link` and `meta` elements, comments, `data:` URIs and the `style`, `on*` and `data-*`
attributes (except `data-test*`) are dropped. It is stored as `<contentHash>.html.gz` plus `<contentHash>.json`, where the
hash is of the trimmed page, so capturing the same page twice keeps one fixture. `FixtureOptions` sets the limits:

| Option | Default | Effect |
|---|---|---|
| `MaxTrimmedBytes` | 512 KB | Cap on a trimmed page before gzip. A larger page is cut at a tag boundary, ends with `<!-- sanare:truncated -->` and is flagged `Truncated`. |
| `MaxPerScript` | 5 | Fixtures kept per script: the newest one with a baseline (pinned) plus the newest others. |
| `MaxTotalBytes` | 50 MB | Compressed size of all fixture files; the oldest unpinned fixture of any script is evicted first. |

`ScriptStore.Prune` and `ScriptStore.Delete` remove the fixtures of the scripts they remove. Capturing and running on
fixtures from the extractor and the author follow in later changes (#134).

## Samples

[samples/README.md](samples/README.md) lists the sample commands, what each
demonstrates, what it needs and how to run it.

## Rate limiting

Every page navigation is paced per host so Sanare does not hammer a site or get
banned. `HostRateLimiter` (`src/Sanare.Core/Throttling`) keeps one schedule
per host (host plus non-default port): consecutive requests are spaced by
`MinDelay` (2 s) plus random `Jitter` (up to 1 s), and a 429, 403 or 5xx
response pauses the host with exponential backoff (5 s, 10 s, 20 s, ... up to
5 minutes, plus jitter), or for longer when the server's `Retry-After` asks
for it. Any other response resets the backoff. Tune it with
`RateLimitOptions`.

The limiter also counts what it did, per host: `GetStatistics(url)`,
`GetAllStatistics()` and `GetTotalStatistics()` return `HostStatistics` with the page
loads admitted (`Requests`, which include the loads an agent makes while it writes or
repairs a script, because every document request claims a turn), the throttle
responses by status, the challenge pages, the pauses applied, the retries
(`BrowserThrottle.GotoAsync` counts its own; other callers report theirs with
`RecordRetry`) and the escalations (`EscalatingScriptRunner` reports a challenged run it
repeats on the next backend with `RecordEscalation`). A navigation answered locally with a 429 because the host is paused
was not admitted and is not counted as a request.

A challenge that a stealthier browser backend may get past can be retried there;
the retry and its effect on the pause and on these counts (`HostStatistics.Escalations`) are described under
[Escalating to a stealthier backend](#escalating-to-a-stealthier-backend).

A challenge or interstitial page is often served with a 200, so the status alone
does not show it. `PlaywrightScriptRunner` takes an optional `IChallengeDetector`
(`TextChallengeDetector.Default` recognises the usual wording and the `cf-mitigated`
header; write your own for other sites). When given one, the script host reads the
last main-frame navigation's headers, title and the first characters of its text, and
the runner asks the detector once the script has ended. A detected challenge is
reported to the browser's limiter with `RecordChallenge` (the same pause as a 429, and
the backoff keeps doubling instead of being reset by the 200) and the run ends as
`ScriptFailure.Throttled`, so it is never mistaken for a changed page. The runner
uses the limiter of its browser session unless one is passed in.

A script's `Http.GetJsonAsync` and `Http.GetPdfTextAsync` calls are paced by the same limiter although they
bypass `BrowserThrottle`: Playwright's request API is performed by the Playwright
driver, not by the browser's network stack, so the CDP interception (and the
Firefox extension) never sees it. The script host therefore asks the Sanare
process over its standard streams (`ScriptHttpBroker`) before each request, which
claims a turn on the limiter (counted in `HostStatistics.Requests` like a page
load), and again with the response, which records the status and runs the
`IChallengeDetector` on the first characters of the body. A 429, 403, 5xx or a
challenge pauses the host for every surface and ends the run as
`ScriptFailure.Throttled` even if the script catches the exception, so it is never
repaired as a script bug. A host paused for longer than `MaxHold` refuses the call
without sending it. Without any limiter the calls are not paced, but a throttle
status or challenge still ends the run.

The browser has two drivers that work differently: Playwright scripts
(`PlaywrightScriptRunner`, attached over CDP from this process), and the
agent's agent-browser MCP server, a separate process whose requests Sanare
never sees directly. Both are covered by one mechanism, `BrowserThrottle`,
which `CloakBrowserSession` and `ScraplingBrowserSession` attach on launch
(`LaunchAsync` takes an optional shared `HostRateLimiter`): it enables CDP
request interception (`Fetch.enable`) on the browser target, so every document
request from any client, any tab, is paused inside Chromium before it leaves.
For an `ExternalBrowserSession` with a CDP endpoint, attach one yourself with
`BrowserThrottle.AttachAsync(session, limiter)`. Camoufox speaks WebDriver
BiDi, which has no request interception, and allows only one BiDi session, which
agent-browser needs. So `CamoufoxBrowserSession` (also taking an optional shared
`HostRateLimiter`) installs a small WebExtension at launch, through a one-off BiDi
session it ends again. The extension's blocking `webRequest` listeners ask a
loopback gate (`NavigationGateServer`, behind a secret path) before every document
request and report every response status back, so the same rules below apply:
the gate holds the request, or redirects it to a local 429 page. It fails open when
the gate is unreachable, and a Firefox `ExternalBrowserSession` is not throttled.

- A request is held until its host's next turn, then released (in Chromium by CDP interception, in Camoufox by the extension).
- When the host is backing off for longer than `MaxHold` (20 s), the request is
  answered locally with a 429 page carrying `Retry-After`; the site is not
  contacted, and agent-browser does not time out waiting.
- Every document response is reported to the limiter, so a 429 seen by the
  agent also pauses Playwright, and the other way round.

Retrying is surface-specific. Hand-written Playwright code can call
`BrowserThrottle.GotoAsync(page, url)`, which waits out the backoff and retries
429/403/5xx up to `MaxRetries` (4) times. `PlaywrightScriptRunner` reports a
script whose page answered 429/403/5xx, or a challenge page the detector
recognised, as `ScriptFailure.Throttled`, which `ScriptedExtractor` throws without
a second run or a repair, so a rate limit never makes the agent rewrite a working
script. The agent is instructed to wait the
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
the agent-browser tests skip when the CLI is not on `PATH`, and CI installs it globally so they run on every pull request. `BackendThrottleTests` repeats the pacing and cross-surface checks on the launched CloakBrowser and Scrapling sessions, and skips a backend that is not installed.

### Escalating to a stealthier backend

A cheap backend is enough for most sites, and a stealthier one costs more (a
license seat, a slower start, a fresh Camoufox per run). `EscalatingScriptRunner`
(`src/Sanare.Core/Scripting`) therefore runs a script on the first backend of an
ordered list and, when that page is a challenge or interstitial, repeats the same
run once on the next one. It implements `IScriptRunner`, as `PlaywrightScriptRunner`
does, so `ScriptedExtractor` and `ExtractionScriptAuthor` take either; the authoring
flow escalates in its `run_script` and `submit_script` runs the same way. Build it
with `EscalatingScriptRunner.For(browser, order, headless, limiter, detector)` around
the browser `BrowserLauncher.LaunchAsync` returned: it starts at that browser's backend
and launches the later ones of `order` on first use, with the same limiter, keeping
them until the runner is disposed. The sample does this unless a backend is chosen
(below).

- **What escalates.** Only a challenge: a page the `IChallengeDetector` recognised
  (`ScriptBrokenException.ChallengeUrl` is set), including a challenge body returned
  to `Http.GetJsonAsync`. A 429, 403 or 5xx status, a script error, a timeout and
  bad output end the run as before, because another browser would meet them too. Without a detector
  nothing escalates.
- **Order.** `BrowserLauncher.DefaultOrder` (CloakBrowser, Scrapling, Camoufox), starting at the
  backend that launched, so a skipped or missing CloakBrowser starts the order at Scrapling.
  A backend that cannot start is skipped at escalation time. An order that starts with
  `lightpanda` (see [Lightpanda](#lightpanda)) escalates from it, and from it only, on more than a challenge.
- **An explicit choice is never escalated away from.** `SANARE_BROWSER` (or the sample's
  `--browser`) set to anything but `auto` is a choice: the sample then uses a plain
  `PlaywrightScriptRunner`. The one exception is an order that starts with `lightpanda` and
  names another backend after it, such as `lightpanda,cloakbrowser,scrapling,camoufox`: naming
  fallbacks after the cheap, rendering-free browser is the opt-in to escalate. Library callers
  choose by what they construct.
- **Bounded cost.** Each backend runs the script at most once per run, in order, so a
  run takes at most one escalation step per backend and never loops. When the last
  backend is challenged too, the run ends as `ScriptFailure.Throttled`, naming the
  backends that were challenged, which `ScriptedExtractor` throws without a repair.
  A challenge on the only (or last) backend is not retried.
- **The pause.** The challenge on the cheaper backend pauses the host in the shared
  `HostRateLimiter`, which would make the stealthier backend wait for a pause it did
  not cause. Before the next backend starts, `RecordEscalation(url)` takes that
  challenge's pause and backoff step back, so the retry starts at once (the pacing
  by `MinDelay` still applies). The challenge stays counted in
  `HostStatistics.Challenges`, and the escalation in `HostStatistics.Escalations`.
  A pause that was already running (a 429, say) is kept, as is anything recorded for the
  host after the challenge. The last backend's challenge pauses the host as usual.
- **Which backend served the page.** `ScriptedExtraction<T>.Backend` (stored,
  authored or repaired) and `AuthoredScript.Backend` name the backend that finally served it;
  the sample prints `served by <backend>` in its result line.

Limits: every run starts again on the first backend, so a site that always challenges
it costs an extra run each time (reorder the list to skip it). The agent's own
browsing while it writes a script, through agent-browser, stays on the backend that
launched and has no challenge detection; only the script runs escalate. A script
written while escalated runs on the first backend again later. Camoufox, last in the default
order, launches a fresh browser per run, as in any scripted run.

### Lightpanda

[Lightpanda](https://lightpanda.io) is a headless browser written for automation, without a rendering engine: pages
load in milliseconds and use little memory, but it is not stealthy and some pages need features it lacks. The `lightpanda`
backend (`BrowserBackend.Lightpanda`, `LightpandaBrowserSession`) runs `lightpanda serve --host 127.0.0.1 --port <free port>` and
attaches over CDP like the other Chromium backends, so scripted extraction, `agent-browser connect` and per-host rate limiting work
as they do for them (clients attach to the session's paced proxy, see Rate limiting). It is **opt-in**: it is never part of the `auto` order, and `BrowserLauncher.DefaultOrder` is unchanged.

```powershell
$env:SANARE_BROWSER = "lightpanda,cloakbrowser,scrapling,camoufox"
dotnet run --project samples/Sanare.Sample -- single https://example.com
```

- **Install.** `BrowserTooling.EnsureLightpandaAsync` downloads the release pinned in
  `src/Sanare.Core/Browser/Tooling/lightpanda/lightpanda.json` (one version and SHA-256 per platform asset) into
  `SANARE_TOOLS_DIR/lightpanda/<hash of the pin>`, checks the checksum before the file is made executable, and reuses it afterwards, so a
  later launch works offline. A mismatch or failed download fails with the URL and the expected checksum and removes the partial file; a
  failed update keeps the working version, like the other tools. `SANARE_LIGHTPANDA_MIRROR` replaces the download's base URL (the
  checksum still applies) and `SANARE_LIGHTPANDA_PATH` uses an executable you already have, with no download. It is not part of
  `EnsureAllAsync`, since it is opt-in and has no Windows build. Renovate keeps the pin current through a regex manager on
  `github-release-attachments`, like uv, and automerges it on the same terms as the other `Browser/Tooling` pins; a unit test requires one
  version and a 64-hex digest for every platform.
- **Platforms.** Lightpanda publishes `lightpanda-x86_64-linux`, `-aarch64-linux`, `-x86_64-macos` and `-aarch64-macos`. Windows (and 32-bit
  systems) has no build, so `BrowserLauncher` skips the backend there with a reason that says so and points at the way out; a launch that names
  only `lightpanda` fails with that reason. The Windows route is to run the Linux binary in WSL and either attach with the `external` backend
  (`wsl lightpanda serve --port 9260`, `SANARE_BROWSER_ENDPOINT=9260`) or point `SANARE_LIGHTPANDA_PATH` at a `.cmd` wrapper that runs
  `wsl.exe -d <distro> -- <path to the binary> %*`. Sanare ships no WSL launcher of its own: a wrapper has to translate paths, ports and the
  process lifetime, which is more than a thin shim, and disposing the session ends only the wrapper's process, not the Linux one behind it.
- **Rate limiting.** Navigations are paced per host with the shared `HostRateLimiter`, and a 429, 403, 5xx or challenge pauses the host as it
  does for the other backends. `BrowserThrottle` cannot do it from outside here, because Lightpanda keeps each page on the CDP connection
  that opened it (a second connection sees no pages, and browser-level `Fetch.enable` is refused), and upstream offers no supported way
  around that yet (shared browsers are only an experimental guest mode that rejects most commands, and several connections driving one
  browser is an open proposal), so two routes pace it:
  - **Scripted runs.** The script host routes its own context's document requests through the same gate as `Http.GetJsonAsync`
    (`NavigationPacing`): it admits each navigation, answers a paused host locally with a 429, and reports each response to the limiter.
    The script host attaches to `LightpandaBrowserSession.DirectEndpoint`, Lightpanda's own endpoint, so it is paced once.
  - **agent-browser and any other client.** `LightpandaBrowserSession.Endpoint` is not Lightpanda's own: it is a small Sanare-owned CDP
    proxy (`LightpandaProxy`) in front of `lightpanda serve`, always started with the session, whether or not the caller passed a limiter
    (a session always has one, a private default when none is given). It opens one upstream connection per client connection, turns on
    document-level `Fetch` interception for every page session that connection attaches, and applies the same rules as `BrowserThrottle`:
    a document request waits for its host's turn, a paused host is answered locally with a 429 (marked so it is not reported back), and
    each document response is reported to the limiter. Its own pauses never reach the client; a client's own `Fetch.enable` keeps its patterns
    next to the proxy's and its `Fetch.disable` leaves the proxy's on; everything else passes through byte for byte. The proxy lives and dies
    with the session.
  Subresources are not paced, as on the other backends.
- **Escalation.** Put `lightpanda` first and name the stealthier backends after it. On top of the challenge rule above, a script that
  fails on Lightpanda with a script error (`Runtime`), a `Timeout`, `InvalidOutput`, `NoData` or `RequiredFieldEmpty` is retried once on the
  next backend, because the page may need rendering that Lightpanda lacks. A compile error, a 429, 403 or 5xx (another browser would meet the
  same) and every failure on any other backend end the run as before. When no later backend can run, the Lightpanda failure is what is
  reported, and a failure on the last backend of the order is not retried. A page whose script finds nothing on Lightpanda (`NoData`,
  `RequiredFieldEmpty`) is therefore tried on a rendering browser before the extractor considers the script broken. The sample treats `lightpanda,...` with at least one more backend as automatic, so it escalates; `--browser lightpanda` alone is a plain choice.
- **Pooling.** A `BrowserPool` never caches Lightpanda: each lease starts its own `lightpanda serve` (it starts in milliseconds) and
  disposing the lease stops it, so runs never share cookies or storage. It is treated like `external` in the isolation table below.
- **Tests.** Unit tests use a fake binary and a fake release feed (`LightpandaBootstrapTests`, `LightpandaBrowserSessionTests`,
  `LightpandaLauncherTests`), so nothing is downloaded in tests or CI. `LightpandaBrowserSessionTests` in the integration project skip unless
  `SANARE_LIGHTPANDA_PATH` names an executable; CI never sets it. To run them against the real binary on Linux or macOS, download the pinned
  asset from the release page, `chmod +x` it, set `SANARE_LIGHTPANDA_PATH` and run
  `dotnet test --solution Sanare.Tests.Integration.slnf --filter-class "*LightpandaBrowserSessionTests"`. Only the checks that need a page
  server on this machine are skipped when the path is a Windows wrapper.

### Reusing a browser (BrowserPool)

By default every extraction launches its own browser and closes it afterwards. For
repeated extractions that start-up dominates the cost, so `BrowserPool`
(`src/Sanare.Core/Browser`) is an opt-in that hands the same running browser to
sequential extractions. Without a pool nothing changes.

```csharp
await using var pool = new BrowserPool(new BrowserPoolOptions { Order = BrowserLauncher.OrderFromEnvironment() });
var runner = pool.CreateRunner(detector);
var extractor = new ScriptedExtractor(author, runner, store) { Pool = pool };
var scheduler = new ExtractionScheduler(extractor);
```

- **Options.** `BrowserPoolOptions` has `Order` (`BrowserLauncher.DefaultOrder` when
  unset), `Headless`, `RateLimiter` (one limiter shared by every pooled browser; the
  pool creates one when unset) and `IdleTimeout` (default 5 minutes, must be positive).
- **Leases.** `pool.LeaseAsync()` (first backend of `Order` that starts) and
  `pool.LeaseAsync(backend)` return an exclusive `BrowserLease`; `lease.Session` is the
  browser, `lease.Reused` says whether it was already running, `lease.Discard()` closes
  it on release, and disposing the lease returns it. Do not dispose `lease.Session`.
- **`CreateRunner(detector)`.** An `EscalatingScriptRunner` over `pool.Order` that leases
  a browser for each script run, as described above. A run that fails because the
  browser itself could not open a page ("The browser ...") discards the lease, so the
  next run starts a fresh browser. Disposing the runner leaves the pool alone.
- **Concurrency is queued.** The pool keeps at most one browser per backend and a
  concurrent lease of it waits, in order of arrival, until the first is released; it
  is never handed the same browser at once and never gets a second one, because
  CloakBrowser's free key has one seat and Camoufox allows one BiDi session. Create
  more pools to extract in parallel.
- **Idle timeout and crashes.** A released browser stays open for `IdleTimeout` and is
  then closed; the next lease launches a new one. A browser that was disposed or has
  crashed (its process exited, or CloakBrowser lost its connection) is closed and
  replaced on the next lease.
- **Batches, crawls and schedules.** With `ScriptedExtractor.Pool` set,
  `ExtractBatchAsync` and `ExtractPagesAsync` hold the pool for the whole batch or crawl,
  which pauses idle expiry, so the browser is reused page to page however long
  a page takes. `ExtractionScheduler` runs on those batches, so its passes reuse the
  browser as long as the interval between passes is shorter than `IdleTimeout`; a longer
  interval closes the idle browser and the next pass launches a new one.

Isolation between runs does not depend on pooling:

| Backend | Reused | What each script run gets | Isolation |
|---|---|---|---|
| CloakBrowser (CDP) | yes | the script host attaches over CDP and opens a new browser context and page, then closes the context | cookies and storage are per context, so the next run sees none |
| Scrapling (CDP) | yes | same as CloakBrowser | same |
| Camoufox (BiDi) | yes | the script host starts its own Firefox from the session's cached launch options (same fingerprint, throttle extension and gate on the shared limiter) | a separate browser per run; nothing persists in the pooled one |
| External | no | a lease attaches to `SANARE_BROWSER_ENDPOINT` anew and disposing it leaves the browser running | as without a pool |
| Lightpanda (CDP) | no | every lease starts its own `lightpanda serve` and disposing the lease stops it | a separate process per lease; nothing persists |

For Camoufox the pool saves the launch-options worker, the throttle extension install and
the gate server, not the Firefox the script launches; CDP backends save the whole browser
start.

#### Pooled authoring

`ExtractionScriptAuthor` can lease from a pool too, so authoring reuses the browser that stored-script runs use:

```csharp
var author = new ExtractionScriptAuthor(agents, pool, sessions: null, challengeDetector);
var extractor = new ScriptedExtractor(author, pool.CreateRunner(challengeDetector), store) { Pool = pool };
```

- **One lease per `AuthorAsync` call.** The call leases the first backend of `pool.Order` that starts. agent-browser
  inspects that browser, and every `run_script` draft, the `submit_script` verification and the decay and second-sample
  checks run on it with `PlaywrightScriptRunner(lease.Session, challengeDetector, pool.RateLimiter)`. The lease is
  returned when the call ends, whether it succeeded, threw or was cancelled; a lease that fails to start is never
  released. A browser that died (the "The browser ..." failures) is discarded instead of returned.
- **Single seat.** The lease is exclusive, so a concurrent author or runner on that backend waits for it. Never call
  `pool.CreateRunner` or lease the same backend from inside authoring.
- **No backend escalation while authoring.** A challenge page blocks the draft on the leased backend and the agent is
  told so; only the next stored-script run, through `pool.CreateRunner`, escalates. With a fixed `IBrowserSession` and a
  runner, authoring stays on that session, as before.
- **Ownership.** The caller owns and disposes the pool; the author never disposes the pool or the leased browser.
- **Sample.** `schedule --reuse-browser` builds a pool from `--browser`, `--headed` and the rate limit flags, authors
  through it and runs stored scripts on it. Like the launch without a pool, a pinned `--browser` list uses the first backend
  that starts and the stored-script runner never escalates; `auto` (or a list that starts with `lightpanda`) escalates
  through the order. Without the flag the sample behaves as before.

CloakBrowser seat: a pool holds a CloakBrowser's only seat for up to `IdleTimeout` after
its last use, and `await pool.DisposeAsync()` frees it at once. A fixed-session author on
a free key needs a second seat while a pool holds one, so author through the pool or on
another backend, or dispose the pool first.

## Integration tests

`ScriptedExtractorOfflineTests` and `ExtractionScriptAuthorOfflineTests` run the scripted flow (write once, reuse
without a model, patch after a redesign, the spent rewrite budget, and the script guard rejecting a forbidden script)
against `ScriptedChatClient`, a model that plays back fixed replies through `ChatClientAgentFactory`, on Playwright's
Chromium. ScriptedFlowOnBrowsersTests runs the same flow, and a stored script with its layout-change failure, on Scrapling's Chromium
and on an external Chromium endpoint (ExternalBrowserSession); the Scrapling cases skip when it cannot be installed.
They need neither OmniRoute nor a CloakBrowser license, so they run in CI. `ExtractionScriptAuthor` takes any
`IAgentFactory`; `ChatClientAgentFactory` agents have no MCP servers, so they cannot browse and only call the host tools.

The tests below talk to the OmniRoute gateway on this machine (the same
`SANARE_MODEL_BASE_URL`/`SANARE_MODEL` settings) and run real chat round trips:
a sum, appended instructions, multi-turn memory within a session, several
agents sharing one runtime, and scripted extraction (write once, run the script with
the gateway switched off, repair after a redesign) on a local page with random
values. They skip when the gateway does not answer, as in
CI. The CloakBrowser test also skips without `CLOAKBROWSER_LICENSE_KEY`, and
the Scrapling and Camoufox tests (several browsers at once, agent-browser
attaching, Scrapling's `RemoteSession`, and an agent run per backend) install
that tooling on first use and skip when it cannot be installed, for example
without Python or pnpm; the skip message quotes the failing install step and its
output. CI passes a read-only token in `SANARE_GITHUB_TOKEN`, which only the `camoufox fetch` step receives (as `GITHUB_TOKEN`) so it is not rate limited.

### Lenovo canary

`.github/workflows/canary.yml` runs daily, on demand and when it, `canary/` or the schema and expected JSON it uses change. It copies the script committed in
`canary/lenovo-yoga-tab-gen-2/` into a fresh script store and runs the sample on the Lenovo Yoga Tab Gen 2 page with
`--expect`, on Scrapling's Chromium and with no reachable model. It fails when a field differs from
`lenovo-yoga-tab-gen-2.expected.json`, when the script no longer runs, or when anything would have rewritten the script.
A red canary means Lenovo changed the page (or blocked the runner): rerun the sample locally, which lets the agent repair
the script, check the comparison by hand and, if the new result is right, commit the repaired `.csx` and `.json` from
`.sanare/scripts` into `canary/lenovo-yoga-tab-gen-2/` and update the expected JSON.

The script store looks a script up by a hash of the page URL and the schema, so editing
`tablet-specs.schema.json` leaves the committed script unfound and the canary would try to author a new one (it has no
model and no pnpm). `CanaryScriptTests` fails when the committed file name no longer matches the schema. After a schema
change, rerun the sample against the page with your own script store, copy the new `.csx` and `.json` into
`canary/lenovo-yoga-tab-gen-2/` and delete the old pair.

### Stealth regression checks

The stealth tests above only assert `navigator.webdriver == false`. `StealthChecks` (`Category=Stealth`) goes further:
it launches each backend that is installed (CloakBrowser with a license key, Scrapling, Camoufox) and visits the
[Sannysoft bot test](https://bot.sannysoft.com/), [BrowserScan's bot detection](https://www.browserscan.net/bot-detection)
and the ScrapingCourse [Cloudflare challenge](https://www.scrapingcourse.com/cloudflare-challenge) and
[antibot](https://www.scrapingcourse.com/antibot-challenge) demos, once per page and backend, through a shared
`HostRateLimiter` (five seconds between pages on a host). It needs the network and real browsers, so it is skipped
unless `SANARE_STEALTH_CHECKS=1` and is never part of `ci`:

```powershell
$env:SANARE_STEALTH_CHECKS = "1"
dotnet test --project tests/Sanare.Core.Tests.Integration --filter-trait "Category=Stealth"
```

A run takes several minutes. It writes `stealth.json` and `stealth.md` to `.a/stealth` (or `SANARE_STEALTH_OUTPUT`). The
JSON holds the date, per backend the version pins (the manifests under `Browser/Tooling`, `Directory.Packages.props` and
the Chromium build CloakBrowser launched) and per page a `pass`, `fail` or `unreadable` verdict with a short detail; the
Markdown is the same as a table. A backend that is not installed is listed as skipped, and the test fails only when no
backend ran at all, never because a page failed.

The verdict parsing lives in `StealthVerdicts` (with its unit tests on tiny hand-written HTML in
`StealthVerdictsTests`). A page whose layout changed, or that answered 429 or 5xx, or whose demo shows neither its
content nor its challenge, is `unreadable`, so only a page that still looks as expected and says the browser was
detected counts as `fail`:

| Page | `pass` | `fail` |
| --- | --- | --- |
| Sannysoft | no result row is marked failed | a row is marked failed |
| BrowserScan | the verdict reads Normal | the verdict reads Robot |
| ScrapingCourse demos | the demo shows its protected content | the challenge is still shown, or the visit ended on a 403 or challenge page |

The Sannysoft table has rows that fail on every automated Chromium (for example `HEADCHR_UA` for a headless user agent), so
a `fail` there is a baseline to watch for change, not necessarily a bug; the workflow only reports a change.

`.github/workflows/stealth.yml` runs every Monday and on demand, separate from the Lenovo canary. It builds and runs the
checks, appends the Markdown to the job summary, uploads both files as the `stealth-results` artifact (kept 90 days; the
history is the artifacts, there is no database) and runs `.github/scripts/Compare-Stealth.ps1` against the previous run's
artifact. The job fails when a backend and page that passed there now fail; `unreadable` and skipped results never count as
a regression, and the first run has nothing to compare with. Set the `CLOAKBROWSER_LICENSE_KEY` repository secret to have
CloakBrowser covered too; without it that backend is reported as skipped. Run `actionlint` on the workflow after changing it.

## Browser tooling

The browsers must stay current to stay stealthy, so their versions are pinned
in [src/Sanare.Core/Browser/Tooling](src/Sanare.Core/Browser/Tooling) and kept
up to date by Renovate:

| Tool | Manifest | Installed by Sanare as |
| --- | --- | --- |
| Scrapling + Patchright Chromium | `scrapling/requirements.txt` (pip lock file) | A Python venv plus `patchright install chromium` |
| Camoufox | `camoufox/requirements.txt` (pip lock file) | A Python venv plus `camoufox fetch` |
| agent-browser | `agent-browser/package.json` (npm registry) | `pnpm install` of its native binary |
| uv | `uv/uv.json` (release version and per-platform SHA-256) | A download into `SANARE_TOOLS_DIR/uv/<version>`, only when no suitable Python is found |
| Lightpanda | `lightpanda/lightpanda.json` (release version and per-platform SHA-256) | A checksum-verified download of the release binary into `SANARE_TOOLS_DIR/lightpanda`, only for the opt-in `lightpanda` backend (no Windows build; see [Lightpanda](#lightpanda)) |
| CloakBrowser | `Directory.Packages.props` (NuGet) | The NuGet package, which downloads the latest browser build on launch |

Renovate automerges every update to these without the usual seven-day
release-age wait (see [renovate.json](renovate.json)); the required CI check
still gates the merge. The manifests are embedded in `Sanare.Core`, and
`BrowserTooling` installs each tool into `SANARE_TOOLS_DIR` the first time it
is needed. It records a hash of the manifest it installed, so the first launch
after an updated Sanare reinstalls that tool from scratch, removing the old
browser build. Folders of old versions that a running browser kept alive are
removed on the next launch. Installs are serialized across processes with a lock
file; a failed install is retried after ten minutes. The first launch of a fresh or
updated tool therefore takes a few minutes while it downloads. Call
`BrowserTooling.EnsureAllAsync()` ahead of time (for example at application start) to
install or update every tool in parallel instead of on the first launch that needs it, or run
`dotnet run --project samples/Sanare.Sample -- tools` to warm a machine up from the command line.

The browser build of a pin moves only with its package (a Camoufox release is stamped with the one browser build it was released with, in its browser-pin.json): `camoufox fetch` installs
the one build the pinned Camoufox release pairs with (even when a newer build exists in
its channel), and Patchright pins its Chromium revision. A Renovate bump of the package
is therefore the only way a new Camoufox or Patchright browser build ships. Upstream keeps
that sound: every Camoufox browser build gets its own `camoufox` release on PyPI (`0.5.9` is
`v158.0.1-beta.41`, `0.5.10b3` is `v159.0-beta.44`) and every Patchright release pins one Chromium
revision, so no separate check for a newer browser build is needed. CloakBrowser is the
exception: it downloads its latest build on launch, and `CloakBrowserSession.LaunchAsync`
traces the Chromium build it launched (`Sanare launched CloakBrowser Chromium <version>`).

The two Python manifests are lock files: `requirements.in` names the top-level packages
and `requirements.txt` is its `uv pip compile` output, so the transitive dependencies are
pinned too and an install is reproducible. Change a top-level pin in `requirements.in`, then
regenerate the lock from the repository root (Python 3.10 is the oldest supported, and
`--universal` keeps one file valid on every platform):

```powershell
uv pip compile src/Sanare.Core/Browser/Tooling/scrapling/requirements.in --universal --python-version 3.10 --output-file src/Sanare.Core/Browser/Tooling/scrapling/requirements.txt
uv pip compile src/Sanare.Core/Browser/Tooling/camoufox/requirements.in --universal --python-version 3.10 --output-file src/Sanare.Core/Browser/Tooling/camoufox/requirements.txt
```

Renovate's `pip-compile` manager bumps the top-level pins in `requirements.in` together with the
lock file, and a weekly lock file maintenance run refreshes the transitive versions. Both
automerge only after the required CI check passes. That check installs Scrapling and Camoufox
through `BrowserTooling` and launches each browser (the agent runs skip without a gateway),
and runs agent-browser against it, so a bad release of any of the three turns CI red instead of merging.
The CI job sets `SANARE_REQUIRE_BROWSER_TOOLING=1`, which turns a failed Scrapling, Camoufox or
agent-browser install in the integration tests into a failure instead of a skip; leave it unset locally,
where a machine without Python or pnpm skips those tests.

### Python without a system Python

`BrowserTooling` picks the Python for the Scrapling and Camoufox environments in this order:

1. `SANARE_PYTHON`, when set, used exactly as given (`python -m venv`, then `pip`).
2. `python` (`python3` off Windows) on `PATH`, when `--version` reports 3.10 or newer; an older one counts as not found.
3. Otherwise uv: `uv venv --python 3.12 <venv>` and `uv pip install --python <venv python> -r <lock file>`, with
   `UV_PYTHON_INSTALL_DIR` and `UV_CACHE_DIR` under `SANARE_TOOLS_DIR/uv`. The `patchright install chromium` and
   `camoufox fetch` steps are unchanged.

For step 3 Sanare uses the `uv` that `SANARE_UV` names, or else downloads the release pinned in
`src/Sanare.Core/Browser/Tooling/uv/uv.json` for the current OS and architecture (Windows, Linux gnu or musl and macOS, on x64
and arm64) into `SANARE_TOOLS_DIR/uv/<version>`, checks its SHA-256 against the pin and extracts it. The extracted uv is reused, so
a later install needs no download for uv itself (uv still fetches Python 3.12 and the packages unless they are mirrored or cached).
A checksum mismatch or failed download fails the install with the URL and expected checksum; `SANARE_UV_MIRROR` replaces the base
URL of the download. When no Python and no uv can be had, the error states that Python 3.10+ is required and lists the ways out: install
Python, set `SANARE_PYTHON`, or set `SANARE_UV`. Whether uv or a Python created an environment is part of its install stamp, so a machine
that gains or loses a Python reinstalls the tool.

pnpm for agent-browser is not bootstrapped: the install fails with a step error naming pnpm when `pnpm --version` does not run. Run `corepack enable pnpm`
or install pnpm 12 (the version CI uses).

Renovate keeps `uv.json` current through a custom regex manager on the `github-release-attachments` datasource: each platform line is one
dependency, and the digest is refreshed from the new release's assets, so a uv bump rewrites the version and every digest in one
automerged PR, on the same terms as the other `Browser/Tooling` pins. A unit test requires one version and a 64-hex digest for every platform.
To test the download for real, run `SANARE_TEST_UV=1 dotnet test --solution Sanare.Tests.Integration.slnf --filter-class "*UvInstallTests"`:
it empties `PATH` of any Python, downloads the pinned uv into a temporary `SANARE_TOOLS_DIR`, creates an environment and installs a package
(it needs network access and skips otherwise).

### Mirrors and offline installs

Install commands inherit the process environment, so each tool's own settings point its download at a mirror or a
pre-seeded cache; Sanare adds no settings of its own:

| Download | Mirror or offline setting |
| --- | --- |
| Python packages (pip) | `PIP_INDEX_URL`, `PIP_EXTRA_INDEX_URL`, or `PIP_NO_INDEX=1` with `PIP_FIND_LINKS=<folder of wheels>` (uv honours `UV_INDEX_URL`, `UV_EXTRA_INDEX_URL` and `UV_FIND_LINKS`, and `UV_NO_INDEX=1`) |
| uv itself | `SANARE_UV_MIRROR` (base URL of the pinned release download), or `SANARE_UV` (an existing executable, no download) |
| Lightpanda | `SANARE_LIGHTPANDA_MIRROR` (base URL of the pinned release download), or `SANARE_LIGHTPANDA_PATH` (an existing executable, no download) |
| agent-browser (pnpm) | `npm_config_registry`, or a pre-filled pnpm store with `npm_config_offline=true` |
| Scrapling's Chromium (`patchright install chromium`) | `PLAYWRIGHT_DOWNLOAD_HOST` (or `PLAYWRIGHT_CHROMIUM_DOWNLOAD_HOST`): a host mirroring Playwright's CDN layout |
| Camoufox (`camoufox fetch`) | `CAMOUFOX_EXECUTABLE_PATH`: the executable of an unpacked Camoufox build; Sanare then skips `camoufox fetch` and Camoufox launches that build |
| CloakBrowser | `CLOAKBROWSER_BINARY_PATH` (a local build, no download) or `CLOAKBROWSER_CACHE_DIR` (a pre-filled cache) with `CLOAKBROWSER_AUTO_UPDATE=false` |

`camoufox fetch` resolves its build through the GitHub API, so it has no mirror host; seed the build the pinned
release pairs with (`camoufox path` prints where a machine with internet installed it). Setting or clearing
`CAMOUFOX_EXECUTABLE_PATH` changes the install stamp, so Camoufox's environment is reinstalled with or without the fetch.

### Reproducible CloakBrowser build

CloakBrowser downloads its latest build on launch. Set `CLOAKBROWSER_VERSION` to an exact build (for example
`158.0.8127.36.1`; `Download.BinaryInfo()` or the launch trace shows the current one) to run against that build instead.
CloakBrowser honours the pin only for a Pro key and silently ignores it for a free key, so `CloakBrowserSession.LaunchAsync`
fails with an `InvalidOperationException` when the launched Chromium is not the pinned build, rather than letting a run
pass against a different build.

## Contributing

Use [Conventional Commits](https://www.conventionalcommits.org/en/v1.0.0/) for
every commit message and pull request title. Open an issue before starting
substantial work.

A review thread counts as resolved once it has a reply that names the fix commit (`Fixed in <sha>: <what changed>`) or says why the suggestion was declined, and is then marked resolved. The `review-threads` job of `ci` fails while a thread is unresolved. [.github/rulesets/main.json](.github/rulesets/main.json) is the intended branch ruleset; apply it with `PUT repos/sommmen/Sanare/rulesets/22615206`.
