# Extraction schemas

Scripted extraction returns one JSON document per page, and `PlaywrightScriptRunner` rejects any script output that
does not match the schema you pass in. A schema is either generated from a C# type with `SchemaJson.Create<T>()` or
loaded from a JSON Schema file with `SchemaJson.Parse(json)`. The sample schemas in
[`samples/Sanare.Sample/Schemas`](../samples/Sanare.Sample/Schemas) show the file form.

## Supported keywords

`JsonSchemaChecker` checks these keywords. Anything else, and any unknown `format`, is ignored.

| Keyword | Checked |
| --- | --- |
| `type` | A single type or a list that may include `null`. |
| `properties` | Declared properties are checked against their own keywords. |
| `required` | A listed property must be present and filled: not `null`, not a blank string, not an empty array. Stricter than JSON Schema on purpose; see below. |
| `additionalProperties` | `false` rejects keys the schema does not declare, which catches a misspelt key. A schema value checks the undeclared keys against it. |
| `items`, `enum` | Every array item is checked; `null` is always accepted for an enum so nullable fields stay nullable. |
| `$ref` | Document-local references only (`#`, `#/$defs/name`, `#/definitions/name`). A reference that does not resolve, loops or points outside the document is skipped rather than failing the page. |
| `anyOf`, `oneOf` | `anyOf` needs at least one matching alternative, `oneOf` exactly one. The problem lists why each alternative failed. A `false` alternative never matches. |
| `format` | `uri` (absolute, with a scheme), `uri-reference`, `date` and `date-time`. |
| `pattern` | An unanchored regular expression on strings, with a one-second timeout. A pattern that is invalid or times out is skipped. |
| `minimum`, `maximum`, `exclusiveMinimum`, `exclusiveMaximum` | Numeric bounds. |
| `minLength`, `maxLength` | String length in Unicode characters (code points), so an emoji counts once. |
| `minItems`, `maxItems` | Number of items in an array. |

Keep the fields nullable (`"type": ["string", "null"]`) when the page may not show them, so a script can return `null`
instead of guessing. `format`, `pattern`, the bounds and the length and size keywords are skipped for `null`.

## Hard and soft checks

Goal: keep the structure strict, but let one implausible optional value be recorded instead of failing the page.

| | Hard: throws `InvalidOutput`, rewrites the script | Soft: kept in the result, listed in `Quality.Issues` |
| --- | --- | --- |
| Structure | Not JSON, `type`, `additionalProperties`, a missing `required` key, `anyOf`/`oneOf` not matching, `$ref` | |
| Value keywords | On a `required` property, or in an `anyOf`/`oneOf` alternative | `pattern`, `format`, `enum`, the bounds, `minLength`, `maxLength`, `minItems`, `maxItems` on a property that is not in its parent's `required` |

A value is soft when it or an ancestor property is optional; array items are as soft as their array. A page with only
soft issues is not a broken script and costs no rewrite. A value that is present but empty still follows the
`required` rules below.

## Require what you cannot do without

Goal: fail fast when the one or two fields a record is useless without go missing, instead of ingesting it.

- `required` means present **and filled**: not `null`, not blank, not an empty array. Numbers and booleans only need
  to be non-null, so `0` and `false` count. Plain JSON Schema would accept `null` for a nullable required field; this
  deviation is deliberate.
- List only the title or id. Leave everything else nullable and optional, and let the consumer decide.
- A missing required key fails the run as `InvalidOutput` (`$.id is required.`); a present but empty one as
  `RequiredFieldEmpty` (`Required fields are empty: $.title`). Both repair the stored script at once, within
  `ScriptRepairPolicy.MaxRewrites`. Empty optional fields never fail a run; a script that quietly stops filling one
  is caught by [extraction health](extraction-health.md#repairing-decay) instead.
- Inside array items each item is checked, and reported with its index, such as `$.products[2].name`.
- Do not list the next-page link in `required`; it is empty on the last page, and a required field that is empty counts as a break.
- From C#, `SchemaJson.Create<T>()` lists a non-nullable `required` member, `[JsonRequired]` member or positional
  record parameter without a default. A nullable member (`string?`, `decimal?`) is never listed, whichever of those it
  is, so `record Product(string Name, decimal? Price)` requires only `name`. To require a nullable field, use a
  schema file.

## Plausibility rules

Goal: say what a plausible value looks like in the schema, so implausible ones are flagged instead of ingested.

```json
"title":  { "type": ["string", "null"], "pattern": "\\S+\\s+\\S" },
"price":  { "type": ["number", "null"], "minimum": 50, "maximum": 5000 },
"images": { "type": ["array", "null"], "minItems": 1 }
```

A title of at least two words, a price in a normal range and at least one image. On optional properties a violation
shows up in `Quality.Issues`; list the property in `required` to make it fail the page instead.

## Result quality

Goal: see how complete a successful result is without walking `Data` again.

Every result from `ScriptedExtractor` (stored, authored or repaired script) carries `Quality`, observed once per leaf
path. It never changes what an extraction returns; the soft violations in `Issues` are the ones the run accepted.

| Member | Holds |
| --- | --- |
| `FilledPaths` | Paths filled in at least one value. List items share one path: `$.items[].price`. |
| `Fields` | Per path: `Count` values, how many are `Filled` and `Valid` (pass the path's value keywords), a `Fingerprint` and, for strings, a power-of-two `LengthBucket`. `Fill` is `Empty`, `Partial` or `Full`, so a price filled in 3 of 20 items shows as `Partial`. |
| `Issues` | One entry per path and violated keyword (`pattern`, `format`, `enum`, bounds, `minLength`, `maxLength`, `minItems`, `maxItems`) with a reason and a count. These are the soft violations above; use them to flag or drop a single record. |

Filled follows the empty-result check: `null`, blank strings, empty lists and objects are not filled, and booleans
never count. A list item missing a key counts as an unfilled value at that path. No value is kept: the fingerprint is a
hash of every value at the path, so long text is reduced to a hash plus a length bucket, and a 500-item list costs one
entry per path.

A value-level rule that keywords cannot express (a plausible range for your catalogue, a discount below the price) is plain C# on `ExtractionHealthOptions.Rules`; it feeds the same `Valid` counts and `Issues`. See [extraction-health.md](extraction-health.md#quality-rules).

## List pages

A page that lists items, such as every product in a category, is an object with an array of objects:

```json
{
  "type": "object",
  "properties": {
    "products": {
      "type": "array",
      "description": "Every product card on the page, in page order.",
      "items": {
        "type": "object",
        "additionalProperties": false,
        "required": ["name", "url"],
        "properties": {
          "name": { "type": "string" },
          "url": { "type": "string", "format": "uri", "description": "Absolute link to the product page." },
          "price": { "type": ["number", "null"], "minimum": 0 },
          "sku": { "type": ["string", "null"], "pattern": "^[A-Z0-9-]+$" }
        }
      }
    }
  }
}
```

The same shape comes from a C# type with a `List<Product>` property. Put the repeated item in `$defs` and point to it
with `"items": { "$ref": "#/$defs/product" }` when several lists share it. Each item is reported with its index, for
example `$.products[2].url is required.`, so a failing selector is easy to locate.

An empty optional list is valid unless it sets `minItems`, which is then recorded as a soft issue; a script that finds
nothing is caught by the empty-result check instead. A list named in `required` must hold at least one filled item.

## Pagination and batches

`ScriptedExtractor.ExtractPagesAsync` follows a listing's "next page" link. Put the link in the schema, and tell it
how to read the link from a page's data:

```csharp
var schema = SchemaJson.Parse(json); // has "products" and "nextPage" (a string or null)
await foreach (var page in extractor.ExtractPagesAsync(
    new Uri("https://shop.example/products?page=1"),
    schema,
    data => data.GetProperty("nextPage").GetString() is { } next ? new Uri(next, UriKind.RelativeOrAbsolute) : null,
    template: "shop.example/products/**",
    maxPages: 20))
{
    Console.WriteLine(page.Data.GetProperty("products").GetArrayLength());
}
```

The link field is empty on the last page, so keep it out of `required`, like any field the page may not show.

Pass a `template` so every page reuses the first page's script instead of each page costing a model call. The
crawl ends at the last page, after `maxPages` (default 10), or when a link is not http(s), leaves the first page's
host or points back at a page already extracted. A page that cannot be extracted throws, as `ExtractAsync` does.

`ExtractBatchAsync` extracts one schema from a list of URLs, for example the detail pages gathered from a listing,
and returns one `BatchExtractionResult` per page. A page whose script broke or could not be written is reported in its
result and the rest still run.

## Scheduling

`ExtractionScheduler` re-extracts a set of pages every interval, on top of `ExtractBatchAsync`. Each pass is yielded
as an `ExtractionRun` with one `BatchExtractionResult` per page:

```csharp
var scheduler = new ExtractionScheduler(extractor);
await foreach (var run in scheduler.RunAsync(
    urls,
    schema,
    interval: TimeSpan.FromHours(6),
    maxRuns: 28,
    template: "shop.example/products/**",
    cancellationToken: stoppingToken))
{
    foreach (var page in run.Results.Where(result => !result.Succeeded))
    {
        logger.LogWarning(page.Failure, "Run {Run}: {Url} failed", run.Number, page.Url);
    }
}
```

The first pass starts at once. `interval` is measured from the start of one pass to the start of the next; a pass that
outlasts it is followed by the next straight away, and passes it missed are not made up. The schedule is bounded by
`maxRuns`, and the next pass starts only when your loop asks for it, so a slow consumer slows the schedule down instead
of piling up passes. Cancelling the token stops it, whether it is waiting or extracting, with an
`OperationCanceledException`. The scheduler keeps nothing between process runs: for a schedule that survives restarts
or follows a calendar, call `ExtractBatchAsync` from a hosted service or a cron job instead. Stored scripts make a
pass cost no model tokens; only a page whose script broke costs a repair.

## Script inputs

A page that depends on what the caller picks, such as a configurator with a size, a colour or a quantity, needs the
caller's values inside the script. Pass them next to the URL and the schema as `ScriptInputs`; the script reads them
from the `Inputs` global (a `JsonElement`, `{}` when there are none):

```csharp
var schema = SchemaJson.Parse(json); // size and price
var small = await extractor.ExtractAsync(url, schema, ScriptInputs.From(new { size = "S" }), template: null, ct);
var large = await extractor.ExtractAsync(url, schema, ScriptInputs.From(new { size = "L" }), template: null, ct);
// small.Source is Authored, large.Source is StoredScript: one script, one model call, and large.Inputs holds { size: "L" }.
```

`ExtractAsync<T>(url, inputs, template, ct)` is the typed form, and `ScriptedExtractor.GetHealth` and
`ScriptStore.Find` have overloads that take inputs. A script then looks like:

```csharp
await Page.GotoAsync(Url);
var size = Inputs.GetProperty("size").GetString()!;
await Page.Locator("#size").SelectOptionAsync(size);
return JsonSerializer.Serialize(new Dictionary<string, object?> { ["size"] = size, ["price"] = await Page.Locator("#price").InnerTextAsync() });
```

`Inputs` is only data. `ScriptGuard` still blocks file, process and network access, `Page.Context`, `Page.APIRequest`
and reflection, so the script cannot do more with the values than drive the page.

### The input schema and the store key

A script is stored per page (or template), output schema and **input schema**. The input schema is `ScriptInputs.Schema` when
you pass one (values are checked against it and a mismatch throws `ScriptInputException`), otherwise it is derived from the
property names of the values, nested objects included; scalar types, `null` and array items are not part of it, so `"S"`, `5`,
`true` and `null` for one property share a script, and so do `[]` and `["x"]`. The key adds the input schema (an explicit
one keyed on its full canonical text) and the sorted names of the file inputs, so property order and whitespace do not matter.

- Different values of one shape (`"S"` and `"L"`, `10` and `10.5`, `"1"` and `1`, `null`) share one script.
- Another property name or other file input names get their own script.
- When a script must differ by value type, pass an explicit `ScriptInputs.Schema`; the key then follows its full text.
- Values, file names, MIME types and file bytes are never part of the key or the script's metadata, only the input schema.
- Without inputs, or with empty ones, the key is exactly what it was before inputs existed, so existing scripts keep working.

Health, decay and the rewrite budget belong to the script, so they are shared by every value of the same input shape. A run's
inputs are returned in `ScriptedExtraction.Inputs`, so the caller can keep them with the result to reproduce a run. The
authoring transcript records only each value's name and JSON kind, since values may be personal data, and for files the name,
size and SHA-256 (never the bytes).

With an explicit `Schema`, `ScriptInputs` checks the values strictly before any work: unlike extraction output, a constraint
(`enum`, bounds, `pattern`, lengths) on an optional property that is present must hold too.

### Authoring with inputs

When inputs are given, the agent's prompt carries the input schema and this run's values, and the script is accepted only if
it follows them:

1. It must read `Inputs` (and `Files`, when files are given); a script that never touches them is rejected without a run.
2. It runs with your values and must pass the usual checks.
3. It runs a second time with other values: the `alternate_inputs` the agent submitted (they must match the input schema), or
   values derived from yours (the next enum value, a number plus one inside its bounds, exclusive ones included, a negated
   boolean; strings stay). `alternate_inputs` equal to your values count as missing. Its data must differ from the first run's,
   otherwise it is rejected as ignoring its inputs. When no other value can be derived, or the sample does not match the input
   schema, for example one free-text property, this step is skipped and only the static check applies. A derived sample that
   fails on the page is ignored; one the agent chose that fails rejects the script.

Prefer an explicit input schema with `enum`, `minimum`/`maximum` (or the exclusive variants) when the page only accepts certain values, so the second
sample is always one the page offers.

## File inputs

A script can attach a file the caller provides to a file input, without ever touching a host file:

```csharp
var inputs = new ScriptInputs(JsonDocument.Parse("{}").RootElement)
{
    Files = { ["drawing"] = new ScriptFile("part.pdf", "application/pdf", File.ReadAllBytes(path)) },
};
await extractor.ExtractAsync(url, schema, inputs, template: null, ct);
```

The script attaches it by the name you gave it:

```csharp
await Page.GotoAsync(Url);
await Files.AttachAsync(Page.Locator("input[type=file]"), "drawing");
```

- **Size.** A file is at most `ScriptInputs.MaxFileBytes` (5 MB). A larger one, a blank name or MIME type, or a file name
  with a directory part (`/`, `\`) throws `ScriptInputException` before any browser or model work.
- **Bytes only.** The file is held in memory and sent to the script host process as bytes inside the run request. `ScriptFiles`
  exposes the names, never the content, and no path exists anywhere in the protocol, so no host path reaches the script
  process. The page sees only the file name you gave it, and its `input.value` is the browser's fake path.
- **The security boundary stays.** `SetInputFiles`/`SetInputFilesAsync`, `IFileChooser` and `IDownload` (and `SaveAsAsync`)
  are still refused when written in a script. The one upload call lives in host code (`ScriptFiles.AttachAsync`), which is
  outside the scripts the guard checks. The guard is a compile-time allow-list, not an operating-system sandbox, and the
  script host still runs as the current user; still only run scripts this application wrote or a person reviewed.
- **Store key.** Only the file input *names* are part of the key (see above), so a different file under the same name
  reuses the script.

The sample's `configure` command shows both: `dotnet run --project samples/Sanare.Sample -- configure --file README.md`.

## Reading a linked PDF

A page often links a document that holds the data, such as a transport tariff as a PDF. A script reads its text with the `Http` global:

```csharp
await Page.GotoAsync(Url);
var href = await Page.Locator("a[href$='.pdf']").First.GetAttributeAsync("href");
var pdf = await Http.GetPdfTextAsync(new Uri(new Uri(Url), href).AbsoluteUri);
var rows = pdf.Text.Split('\n')
    .Select(line => line.Split('\t'))
    .Where(cells => cells.Length >= 2)
    .Select(cells => new { zone = cells[0], price = cells[^1] });
return JsonSerializer.Serialize(new { rows });
```

- **Lines.** `PdfText.Text` holds one line per row of text on a page, pages separated by a blank line, and `Pages` the text of each
  page. Words on one row are joined by a space, and a wide gap, as between table columns, by a tab, so a table row stays one
  line and its cells can be split. Layout is reconstructed from word positions, so a cell that wraps over several lines is
  several lines.
- **Limits.** Only `http` and `https`, GET only, redirects at most 5 hops, the answer must be 2xx and at most
  `ScriptHttp.MaxDocumentBytes` (10 MB), and the call fails when the answer is not a PDF.
- **No text layer.** A scanned PDF holds only images, so the call fails with an error saying it has no text layer instead of returning
  empty text. There is no OCR. The error surfaces as a `ScriptFailure.Runtime` failure of the run.
- **Rate limits.** Each hop waits for its host's turn on the same `HostRateLimiter` as page loads and is counted there; a 429, 403,
  5xx or challenge ends the run as `ScriptFailure.Throttled` (see [DEVELOPMENT.md](../DEVELOPMENT.md#rate-limiting)).
- **The security boundary stays.** The script gets text only. The download goes through the host-provided call, and PDF parsing
  runs inside the script host, so `System.IO`, `HttpClient`, PdfPig and every other file or download API stay refused by `ScriptGuard`.
- **Authoring.** The agent's prompt describes `Http.GetPdfTextAsync`, so a schema whose data sits in a linked PDF can be authored
  like any other; the stored script reruns with no model call.

The sample's `pdf` command shows it without a model: `dotnet run --project samples/Sanare.Sample -- pdf <url of a PDF>`.
