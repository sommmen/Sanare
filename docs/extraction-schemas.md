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