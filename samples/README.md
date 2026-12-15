# Sanare samples

Runnable examples of Sanare's public API, one sub-command per use case.

[`Sanare.Sample`](Sanare.Sample) is a single console app. Each sub-command
demonstrates one public entry point of `Sanare.Core`, such as
`ScriptedExtractor.ExtractPagesAsync`, `ExtractionScheduler.RunAsync` or
`BrowserLauncher.LaunchAsync`, and runs without arguments: `pages`, `batch`,
`schedule` and `template` default to
[books.toscrape.com](https://books.toscrape.com), a public site made for
scraping practice, and `single` and `agent` to `https://example.com`.

The first run of a page has an agent write a Playwright script and commit it to
a local git store; every later run reuses the committed script with no model
call.

Status: the samples track the library on `main`, which is being rebuilt feature
by feature. Every command except `store` needs a browser, and every command
except `browser` and `store` also needs a running OmniRoute gateway.

```console
$ dotnet run --project samples/Sanare.Sample -- --help
Sanare samples: one sub-command per use case. Usage: Sanare.Sample <command> [arguments]

  single    Extract one page: an agent writes a script once, later runs reuse it without a model.
  pages     Follow a paginated listing with ExtractPagesAsync, one script shared by every page.
  batch     Extract a list of URLs with ExtractBatchAsync; one failing page does not stop the rest.
  schedule  Re-extract a set of pages every interval with ExtractionScheduler; Ctrl+C stops it.
  template  Share one stored script between pages of the same template.
  configure Configure a page with script inputs: one stored script reads the size from `Inputs` for several sizes, and can attach a file.
  catalog   Collect every entry of a tablet lister, visit each product page and cross-check the prices; Lenovo NL or Honor Benelux, one schema.
  browser   Pick a browser backend and see which one launched and why the others were skipped.
  agent     Let an agent browse a page with the agent-browser MCP server and answer a free-form question; no script is written.
  store     Maintain a script store: sync it with a remote, prune scripts nobody has used for a while and report their health.
  tools     Install or update the browser tooling ahead of time, so the first launch does not wait for it.
...
```

## Requirements

| Requirement | Needed by |
| --- | --- |
| .NET SDK 11.0, pinned in [global.json](../global.json) (rolls forward to the latest feature band) | every command |
| A browser: Python 3.10+ on `PATH` for the Scrapling and Camoufox backends (or uv, which Sanare downloads, see `SANARE_UV` and `SANARE_UV_MIRROR` in DEVELOPMENT.md), a CloakBrowser license key in `CLOAKBROWSER_LICENSE_KEY`, an already running CDP or WebDriver BiDi browser in `SANARE_BROWSER_ENDPOINT`, or (opt-in, Linux and macOS) `--browser lightpanda`, which downloads a pinned Lightpanda | every command except `store` and `tools` |
| A running OmniRoute gateway (default `http://127.0.0.1:20128/v1`) | `single`, `pages`, `batch`, `schedule`, `template`, `configure`, `agent` |
| Node.js with `pnpm` on `PATH`, for agent-browser | `single`, `pages`, `batch`, `schedule`, `template`, `configure`, `agent` |

Sanare installs and updates the browser tooling (Scrapling, Camoufox,
agent-browser) itself on first use, and the sample's build downloads the
GitHub Copilot CLI; nothing needs installing by hand. The environment variables
(`SANARE_BROWSER`, `SANARE_MODEL_BASE_URL`, `SANARE_MODEL`, `OMNIROUTE_API_KEY`
and the rest) and the known-good versions are in
[DEVELOPMENT.md: Prerequisites](../DEVELOPMENT.md#prerequisites) and
[Agents and OmniRoute](../DEVELOPMENT.md#agents-and-omniroute).

## Quickstart

Run from the repository root of a fresh clone.

1. Build the sample and list its commands:

   ```powershell
   dotnet run --project samples/Sanare.Sample -- --help
   ```

   It prints the command list shown above. This needs only the .NET SDK.

2. Check that a browser backend starts; no model is called:

   ```powershell
   dotnet run --project samples/Sanare.Sample -- browser
   ```

   It prints which backend launched and its endpoint, and why any backend
   before it was skipped. When none starts, it prints every backend's reason.

3. With OmniRoute running, extract three pages of a paginated listing:

   ```powershell
   dotnet run --project samples/Sanare.Sample -- pages --max-pages 3
   ```

   The output has this shape (values in angle brackets vary):

   ```text
   Browser: <backend> (<protocol>) at <endpoint>
   Following https://books.toscrape.com/catalogue/page-1.html for up to 3 pages (template: books.toscrape.com/catalogue/page-*)

   Page 1: authored by '<model>' as <script>.csx, committed <commit> (<seconds>s, <n> tokens)
     next: https://books.toscrape.com/catalogue/page-2.html
   { ...page data as JSON... }
   ...
   Extracted 3 pages, stopped at --max-pages 3.
   ```

   The first run writes the script and can take several minutes.

4. Check that it worked: run the same command again. Every page now reports
   `stored script <commit>, no model call`, and the commit that added the
   script is in the store:

   ```powershell
   git -C .sanare/scripts log --oneline
   ```

## Commands

Run `dotnet run --project samples/Sanare.Sample -- <command> --help` for a
command's options. Without a command name the arguments go to `single`.
Commands that write scripts use the git store in `.sanare/scripts` (ignored by
this repository's git) unless `--store <dir>` says otherwise. The store is a plain git repository you can open
in VS Code, and every run prints its path and, after an authoring run, the path of the agent session transcript
(`.sanare/sessions/<id>.jsonl`) that the script's `Sanare-Session` commit trailer names; see
[docs/agent-sessions.md](../docs/agent-sessions.md).

| Command | Shows | Needs |
| --- | --- | --- |
| `single [url] [--schema f] [--expect f] [--price-url u --price-schema f]` | `ScriptedExtractor.ExtractAsync<T>(url)`, or `ExtractAsync(url, schema)` with `--schema`, on one page, the script's history and a comparison with expected data. With `--price-url` and `--price-schema` it makes a second extraction of a shop page for the price the product page lacks and merges the two results (see [Honor price](#honor-price)) | browser, OmniRoute, pnpm |
| `pages [url] [--max-pages n] [--template t]` | `ExtractPagesAsync` following a listing's next-page link until the last page or `--max-pages`, printing each page's source (authored, stored or repaired) | browser, OmniRoute, pnpm |
| `batch [url ...] [--template t]` | `ExtractBatchAsync`: the first page authors the script, the rest reuse it, and a failing page is reported without throwing | browser, OmniRoute, pnpm |
| `schedule [url ...] [--interval s] [--runs n] [--template t] [--schema f]` | `ExtractionScheduler.RunAsync`: re-extracts the pages every interval for `--runs` passes, printing each pass and per page whether the script was reused; Ctrl+C stops it | browser, OmniRoute, pnpm |
| `template [url ...] [--template t] [--schema f]` | `ExtractAsync<T>(url, template, ct)`, or `ExtractAsync(url, schema, template, ct)` with `--schema`, on two pages of one template resolving to a single stored script | browser, OmniRoute, pnpm |
| `configure [url] [--size list] [--file path]` | `ExtractAsync(url, schema, ScriptInputs, template, ct)` on a configurator page for several sizes: the first size authors one script that reads `Inputs`, the others reuse it with no model call, and the summary counts the stored scripts. Without a URL it serves a local fixture page (a size select that updates a price, and a file input that shows the uploaded name, size and first line). `--file` reads a file of at most 5 MB in the sample and hands the bytes to the script, which attaches it with `Files.AttachAsync`; the page's read-back is printed. See [Script inputs](../docs/extraction-schemas.md#script-inputs) | browser, OmniRoute, pnpm |
| `pdf <url>` | The script `Http.GetPdfTextAsync(url)` reading a PDF by URL: prints its text with one line per table row, cells tab separated. Runs a fixed script, so it calls no model; the request is paced by the host rate limiter, and a PDF over 10 MB or without a text layer fails with a clear error. See [Reading a linked PDF](../docs/extraction-schemas.md#reading-a-linked-pdf) | browser |
| `catalog [url] [--vendor lenovo\|honor] [--max-items n] [--expect-count n] [--concurrency n]` | A lister-to-PDP flow on one of two tablet shops, Lenovo NL (the default) or Honor Benelux (`--vendor honor`, from `https://www.honor.com/benelux/tablets/`), both filled into the same `TabletListing` and `TabletDetail` types: one `ExtractAsync` script reveals every lister entry (Lenovo scrolls and clicks "load more"; Honor has no such button), every product page then runs one shared script, and the lister and product page prices are compared per item. Each vendor adds only its own locale, viewport and page notes ([`TabletVendor.cs`](Sanare.Sample/TabletVendor.cs)) to the shared schema descriptions. Honor's product pages show no price or part number, so those stay null and compare equal; the shop price is `single`'s `--price-url` job, not the catalog's. Blocks (429, 403, 5xx or a challenge page) back off and retry; the run summary prints items found, and the page loads, blocks, pauses and retries that the library's `HostRateLimiter` counted, and the duration. Paces slower than the other commands by default (`--min-delay 3`, `--jitter 2`, `--backoff 10`, `--max-retries 3`). Hits a live site that can change, so it is not part of CI and has no automated test | browser, OmniRoute, pnpm |
| `browser [--browser list] [--headed]` | `BrowserLauncher.LaunchAsync`: which backend launched and why the others were skipped or failed (CloakBrowser without its key, External without an endpoint, a taken seat); when none starts, every command prints the `AggregateException` reasons. Calls no model | browser |
| `agent [url] [--question q]` | A `CopilotAgentFactory` agent with the agent-browser MCP server attached to the launched browser answering a free-form question, with no scripted extraction | browser, OmniRoute, pnpm |
| `store sync\|prune <days> [--sessions]\|health` | `ScriptStore.Sync` and `Prune` against a local folder or a `--remote`; `--sessions` also deletes transcripts older than `<days>` via `SessionLog.Prune`; `health` prints `ScriptHealthStore.GetReport` per host and with `--fail-on-decay` exits non-zero when a script is `Decayed`; `--sync-health` (with `--remote`) also shares health through the `sanare-health` branch, see [docs/extraction-health.md](../docs/extraction-health.md#sharing-health-between-machines) | nothing |
| `tools [install]` | `BrowserTooling.EnsureAllAsync`: installs or updates Scrapling, Camoufox and agent-browser in parallel and prints where each lives; calls no model and launches no browser | Python 3.10+ (or uv, which Sanare downloads), pnpm |

One command line per row:

```powershell
dotnet run --project samples/Sanare.Sample -- single
dotnet run --project samples/Sanare.Sample -- pages --max-pages 3
dotnet run --project samples/Sanare.Sample -- batch
dotnet run --project samples/Sanare.Sample -- schedule --interval 20 --runs 3
dotnet run --project samples/Sanare.Sample -- template
dotnet run --project samples/Sanare.Sample -- single https://www.honor.com/benelux/tablets/honor-magicpad-4/ --schema samples/Sanare.Sample/Schemas/tablet-specs.schema.json --price-url https://beneluxshop.honor.com/products/honor-magicpad4.json --price-schema samples/Sanare.Sample/Schemas/honor-magicpad-4-shop.schema.json
dotnet run --project samples/Sanare.Sample -- pdf https://www.w3.org/WAI/WCAG20/Techniques/working-examples/PDF20/table.pdf
dotnet run --project samples/Sanare.Sample -- catalog --max-items 5
dotnet run --project samples/Sanare.Sample -- catalog --vendor honor
dotnet run --project samples/Sanare.Sample -- browser --browser scrapling,camoufox --headed
dotnet run --project samples/Sanare.Sample -- agent https://example.com --question "What does this page say?"
dotnet run --project samples/Sanare.Sample -- store prune 30
dotnet run --project samples/Sanare.Sample -- store health --fail-on-decay
```

Options shared by the commands that write scripts (`single`, `pages`, `batch`,
`schedule`, `template`, `catalog`) and, where they apply, `browser` and `agent`:

| Option | Maps to | Default |
| --- | --- | --- |
| `--browser <list>` | the order passed to `BrowserLauncher.LaunchAsync`: `auto` or a comma-separated list of `cloakbrowser`, `scrapling`, `camoufox`, `lightpanda`, `external` | `SANARE_BROWSER`, else `auto`; only `auto`, or a `lightpanda,...` order that names a backend after it (such as `lightpanda,cloakbrowser,scrapling,camoufox`), lets a failing page be retried on the next backend (`served by <backend>` shows which backend served it). `lightpanda` is opt-in, downloads a pinned binary on Linux and macOS and is unavailable on Windows (see [DEVELOPMENT.md](../DEVELOPMENT.md#lightpanda)) |
| `--headed` | `headless: false` (ignored by `external`) | headless |
| `--store <dir>`, `--remote <url\|path>` | `new ScriptStore(directory, remote)`, which merges and pushes the remote on every write | `.sanare/scripts`, no remote |
| `--no-repair` | `ScriptedExtractor.RepairBrokenScripts = false`: a broken script throws instead of being rewritten | repair on |
| `--backoff <s>`, `--max-backoff <s>`, `--max-retries <n>` | `RateLimitOptions.BackoffBase`, `MaxBackoff` and `MaxRetries`; `catalog` retries a blocked page that many times, the other commands use them for the shared limiter | library defaults (5 s, 5 min, 4) |
| `--max-rewrites <n>`, `--rewrite-window <span>` | `RepairPolicy.MaxRewrites` and `RepairPolicy.RewriteWindow`, the rewrite budget of one script, shared by hard-break and decay repairs | 3 per 1 day |
| `--min-delay <s>`, `--jitter <s>` | `RateLimitOptions.MinDelay` and `Jitter`, handed to the launched browser's `HostRateLimiter` through `BrowserLauncher.LaunchAsync(order, headless, rateLimiter)`, which keeps the skip reasons and the retry of a taken CloakBrowser seat; an `external` browser is not throttled | library defaults |

## Schemas

[`Sanare.Sample/Schemas`](Sanare.Sample/Schemas) holds JSON files for
`--schema` and `--expect`. `single`, `pages`, `batch`, `schedule` and `template`
accept `--schema`; only `single` accepts `--expect`.

| File | Use |
| --- | --- |
| [`page-outline.schema.json`](Sanare.Sample/Schemas/page-outline.schema.json) | A small JSON Schema for any page's outline, for `single <url> --schema`. It requires `title`, so a run that leaves it null or blank fails and repairs the script. |
| [`tablet-specs.schema.json`](Sanare.Sample/Schemas/tablet-specs.schema.json) | A large nested schema for the specs of any tablet product page, Lenovo or Honor alike, for `single <url> --schema`; the same file filled both columns of [the comparison](comparison/README.md). It requires the product `name`; every other field may stay null, and `title`, `price` and `battery.capacityMah` carry soft plausibility rules (see [extraction schemas](../docs/extraction-schemas.md)). |
| [`honor-magicpad-4-shop.schema.json`](Sanare.Sample/Schemas/honor-magicpad-4-shop.schema.json) | The small partial schema for the Honor Benelux shop's product JSON: `price` as a plain euro number and the `variant` it belongs to, for `single <shop json url> --schema`, or as `--price-schema`. |
| [`lenovo-yoga-tab-gen-2.expected.json`](Sanare.Sample/Schemas/lenovo-yoga-tab-gen-2.expected.json) | Hand-checked data for that page, for `single <url> --expect`, which lists every field that differs. |

Without `--schema`, `single` uses the
[`WebPageInfo`](Sanare.Sample/WebPageInfo.cs) record. Its `Title` is a
non-nullable `required string`, so `SchemaJson.Create<WebPageInfo>()` lists
`title` in `required` and a run that leaves it null or blank fails and repairs
the script; its nullable members stay optional.

The full commands for both schemas are in
[DEVELOPMENT.md: Scripted extraction](../DEVELOPMENT.md#scripted-extraction),
and the schema keywords Sanare supports are in
[docs/extraction-schemas.md](../docs/extraction-schemas.md).

## Honor price

The Honor Benelux product page states no price; its "Nu kopen" shop (a Shopify store) does, in its product JSON. `single`
fills a tablet's price from there with two partial extractions and a merge, all built from existing parts:

```powershell
dotnet run --project samples/Sanare.Sample -- single https://www.honor.com/benelux/tablets/honor-magicpad-4/ `
  --schema samples/Sanare.Sample/Schemas/tablet-specs.schema.json `
  --price-url https://beneluxshop.honor.com/products/honor-magicpad4.json `
  --price-schema samples/Sanare.Sample/Schemas/honor-magicpad-4-shop.schema.json
```

1. The product page is extracted with `tablet-specs.schema.json` minus its `price` property, so the script is not asked for what
   the page does not state.
2. The shop JSON is extracted with `honor-magicpad-4-shop.schema.json`; the script navigates to the `.json` URL and reads
   the body text, which the script sandbox already allows.
3. `TabletPriceMerge` ([`TabletPriceMerge.cs`](Sanare.Sample/TabletPriceMerge.cs)) merges them: a spec value the product page
   filled wins over the shop's, `price` is the lowest variant price in euro as a plain number, and the run prints the
   variant it came from.

The result validates against `tablet-specs.schema.json` with `price` filled. Both `--price-url` and `--price-schema` are needed,
and both extractions have their own stored script. It hits live sites that can change, so the run is not part of CI; the merge
itself is covered offline by `TabletPriceMergeTests`.

## Two vendors, one schema

[`comparison/`](comparison/README.md) puts a Lenovo and an Honor tablet side by side, each from a real run of the
`catalog` and `single` commands against the live site: name, part number and the nested spec fields of
`tablet-specs.schema.json`, with a dash where a site does not state a field; the Honor price is described in [Honor price](comparison/README.md#honor-price). It names the commands that produced it and
the date, and holds the raw JSON. Like `catalog`, it is a snapshot of live sites that change and is not part of CI; rerun the commands to refresh it.

## Limitations

- Every command except `store` launches a real browser, and all but `browser`
  and `store` call a model through OmniRoute; only `store` and `--help` run on a
  bare .NET SDK. Run `browser` first to tell a browser problem from a model one.
- The free CloakBrowser tier allows one browser at a time; without a key the
  launcher skips CloakBrowser and uses Scrapling or Camoufox.
- The first run of a page writes its script and spends model tokens; delete it
  with `ScriptStore.Delete`, or `git rm` it in `.sanare/scripts` and commit, to
  have it written again.

## Where next

- [README.md](../README.md): what Sanare is.
- [DEVELOPMENT.md](../DEVELOPMENT.md): build, test, environment variables,
  browser backends and how scripted extraction works.
- [docs/](../docs): extraction schema keywords and the original product idea.
- `dotnet run --project samples/Sanare.Sample -- <command> --help`: every
  option of a command.
