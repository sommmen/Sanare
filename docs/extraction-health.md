# Extraction health

A stored script keeps returning data after a site changes, just less of it or
worse. Health tells you when that happens, before anyone reads the data.
A script that decayed is re-authored as [described below](#repairing-decay).

## What it tells you

Every extraction adds, per field, how many values were filled and how many
passed their schema keywords (see [extraction-schemas.md](extraction-schemas.md)).
A field is a leaf path; list items share one path, as in `$.items[].price`.
Once `MinSamples` values were seen, the field's fill and valid rates are frozen
as its baseline. The rates of the last `WindowSize` values are compared to it.
A repaired or rewritten script keeps its baseline, so a rewrite that returns
less is still reported.

| Status | Meaning |
|---|---|
| `Healthy` | No field dropped noticeably, or too little was seen to tell. A field that was always rarely filled stays healthy. |
| `Degraded` | A field's fill or valid rate is `DegradedThreshold` or more below its baseline. |
| `Decayed` | A field's fill or valid rate is `DropThreshold` or more below its baseline, or its value is [constant across distinct pages](#constant-values). |

A script's status is its worst field's. Every status other than `Healthy`
carries reasons such as `battery.capacityMah fill 48% (baseline 96%)` or
`price valid 20% (baseline 99%)`. A field the script stops returning counts as
unfilled. A run no longer fails because a field the script once filled is empty; only
a field the schema lists in `required` does that.

## Options

`ExtractionHealthOptions`, passed to `ScriptHealthStore`:

| Option | Default | Meaning |
|---|---|---|
| `WindowSize` | 50 | Values per field the rolling window holds. |
| `MinSamples` | 10 | Values needed before the baseline is frozen. |
| `DropThreshold` | 0.3 | Drop below the baseline that is `Decayed`. |
| `DegradedThreshold` | 0.15 | Drop below the baseline that is `Degraded`. |
| `MinBaseline` | 0.5 | Baselines below this are not watched. |
| `Rules` | none | Your own value checks, see [Quality rules](#quality-rules). |
| `DetectConstantValues` | `true` | Switches the constant-value signal off. |
| `MinDistinctPages` | 5 | Distinct latest pages that must return one value for a field to count as constant. |
| `MinBaselineVariety` | 0.5 | Share of distinct values among a field's first `MinSamples` pages it needs to be watched for constant values. |
| `ConstantValueExcludedPaths` | none | Paths never judged for constant values. |

## Quality rules

The schema keywords cover what a value looks like; rules cover what only you
know. A rule is plain C# on `ExtractionHealthOptions.Rules`, kept in the process
and not stored with a script. A value that fails a rule counts as not valid, so it
lowers the field's valid rate exactly like a broken schema keyword and can make it
`Decayed` (`price valid 20% (baseline 99%)`). It is listed in `Quality.Issues`
(keyword `rule:<name>`, or `rule` for a record rule) but never throws, never
fails the extraction and never changes `ExtractionSource`; only `required` does that.

```csharp
var rules = new QualityRules()
    // Per path: runs on every filled value, for each item of a list path such as $.items[].price.
    .Add("$.battery.capacityMah", value => value.GetInt32() is >= 1000 and <= 20000, "plausible mAh")
    // Whole record: cross-field checks. Each issue names the path whose value is invalid.
    .Add(record => record.GetProperty("discountPrice").GetDouble() >= record.GetProperty("price").GetDouble()
        ? [new QualityIssue("$.discountPrice", "The discount price should be below the price.")]
        : []);
var health = new ScriptHealthStore(".sanare/health", new() { Rules = rules });
var extractor = new ScriptedExtractor(author, runner, store, health);
```

Only filled values are judged: an empty optional path is a fill problem. A rule
that throws (for example `GetInt32()` on a string) counts as failed for that
value and the exception message is recorded in the issue; it never escapes.

## Constant values

A script whose selector starts matching a page header or banner keeps returning
filled, valid data, but the same data on every page. Zero-config, on by default:
per field, health keeps a hash of the page URL next to a hash of the value (and,
for strings, a length bucket), never the value. A field becomes `Decayed` with a
reason such as `title constant across 12 pages` when

- its latest `MinDistinctPages` or more distinct pages all returned one value, and
- among its first `MinSamples` pages at least `MinBaselineVariety` of the values
  were distinct.

The same page extracted again counts once, so repeating one URL never looks
constant. A field that was constant from the start, such as a currency code, a
single-brand shop or a boolean, is never flagged. A different value on a later page
ends the run and the field recovers. Turn it off with `DetectConstantValues = false`
or leave single paths out with `ConstantValueExcludedPaths`.

## Where it is kept

`.sanare/health/<script-file>.health.json`, next to the script store and outside
its git repository, so a run makes no commit. For a store at another folder the
health lives in a sibling folder, or pass your own `ScriptHealthStore` to
`ScriptedExtractor`. Only rates, short value fingerprints, hashes of the latest `WindowSize` pages and values per field, and up to three
reference URLs per field are kept, never extracted text. A file from before the constant-value signal loads as it is and fills the page window as pages come in. Writes are atomic and
safe across processes; a corrupt file resets that script's history and the
extraction still returns its data.

## How to poll it

- `ScriptedExtraction<T>.Health`: the script's health after this run.
- `ExtractionRun.Health`: one scheduled pass, with the fields that got worse
  (`Worsened`) or recovered (`Recovered`) since the previous pass.
  `ExtractionRunHealth.From(results, previous)` does the same for batches.
- `ScriptedExtractor.GetHealth(url, schema, template)`: reads the recorded
  health without extracting.

The sample's `batch` and `schedule` print a health line per script and take
`--fail-on-decay` to exit non-zero when any script is `Decayed`.

## Reporting on a whole store

`ScriptStore.List()` enumerates the committed scripts as `StoredScriptInfo` (file name, template or page
key, host, authored and verified times). `ScriptHealthStore.GetReport(store)` joins that list with the
recorded health, grouped by host, as a `ScriptHealthReport`: per host, how many scripts are `Healthy`,
`Degraded` or `Decayed` (unhealthiest first, with their reasons) and how many have no health yet. A script
nothing was recorded for, or whose health file is missing or corrupt, is listed without health rather than
reported healthy, and the report never throws for it. `ScriptHealthReport.HasDecay` says whether any script
is `Decayed`. Reading needs no browser and no model.

The sample prints it with `store health [--store <dir>] [--health <dir>] [--remote <url>] [--sync-health] [--fail-on-decay]`;
`--fail-on-decay` exits non-zero when any script is `Decayed`, and `--remote` syncs the scripts first (and the health too with
`--sync-health`, see [Sharing health between machines](#sharing-health-between-machines)):

```text
a.example: 2 scripts, 1 healthy, 1 degraded, 0 decayed, 0 no health yet
  Degraded      a.example/q/** (a.example-q-1a2b3c4d5e6f.csx)
    battery.capacityMah fill 80% (baseline 100%)
  Healthy       a.example/p/** (a.example-p-6f5e4d3c2b1a.csx)
b.example: 2 scripts, 0 healthy, 0 degraded, 1 decayed, 1 no health yet
  Decayed       b.example/p/** (b.example-p-0a1b2c3d4e5f.csx)
    battery.capacityMah fill 50% (baseline 100%)
  No health yet https://b.example/new/1 (b.example-new-1-a0b1c2d3e4f5.csx)
4 scripts on 2 hosts: 1 decayed, 1 degraded.
```

`ScriptStore.Prune` deletes the health file of every script it removes, so a pruned script's history does not
outlive it; pass the `ScriptHealthStore` you use, or leave it out for the store's default health folder.

## Sharing health between machines

Health is kept per machine, in files outside the script repository. When several machines share one script store
through a remote, `ScriptStore.SyncHealth` (sample: `--sync-health`) lets them share what they saw too, so a report
on one machine also covers the pages another one extracted. It is off by default: with it off, `ScriptStore.Sync()`
does exactly what it did before and creates no extra branch or commit.

```csharp
var store = new ScriptStore(".sanare/scripts", remote) { SyncHealth = true };
store.Sync();                                   // scripts, then health
var report = new ScriptHealthStore(store.DefaultHealthDirectory).GetReport(store);
```

- **Branch layout.** With the option on, `Sync()` additionally fetches, merges and pushes an orphan branch named
  `sanare-health` (`ScriptStore.HealthBranch`), which shares no history with the script branch, so the scripts'
  history stays clean. Each machine writes only its own files, `health/<machine-id>/<script-file>.health.json`, so
  machines never edit each other's files and the branch only ever fast-forwards or merges trivially.
- **Machine id.** `<machine-id>` is a GUID created on the first health sync and kept in `.sanare/machine-id` (a sibling
  of the script store, `ScriptStore.DefaultMachineIdFile`). Delete the file and the machine gets a new id and a new folder.
- **Reading.** For each script, `GetReport` unions the machines' recent observations (de-duplicated by timestamp and
  page), recomputes the rolling window over the union and judges the status on that. This machine's own file stays the
  source of truth for its own state; the other machines' files are read as of the last health sync, so run `Sync()`
  first for fresh numbers. Only scripts still in the store are reported.
- **When it is written.** Health is committed to the branch only by an explicit `Sync()` or `store sync --sync-health`,
  never per extraction, so a run still makes no commit. A sync makes at most one health commit and none when nothing changed.
- **Pruning.** `Prune` deletes the local health file; the next health sync deletes this machine's file for the pruned
  script from the branch.
- **Failures.** Any failure of the health branch (an unreachable remote, a rejected push) is reported in
  `ScriptStore.LastSyncError`; `Sync()` never throws and no write fails because of it.

Health files written before this option (without per-observation timestamps) keep working: their observations count as the
oldest in a union, and new ones are timestamped from the next extraction on.

## Repairing decay

`ScriptedExtractor.RepairPolicy` (a `ScriptRepairPolicy`) says when a script is rewritten
by the agent. A hard break (a compile error, invalid output, no data, an empty
`required` field) is repaired at once. A `Decayed` script keeps returning data, so its
repair is a trade between freshness and model cost:

| Setting | Default | Meaning |
|---|---|---|
| `MaxRewrites` | 3 | Rewrites of one script per `RewriteWindow`, decay repairs and hard-break repairs together. `null` means no limit. |
| `RewriteWindow` | 1 day | The period `MaxRewrites` counts over. |
| `RepairOnDecay` | `true` | `false` spends no model calls on decay; hard breaks are still repaired. |
| `RepairDelay` | zero | How long a script may stay decayed before it is rewritten, from when the decay was first seen (`ScriptHealth.DecayedSince`), for data that rarely goes stale, such as 60 days. Never delays a hard break. |
| `ShouldRepair` | none | Called with the script's `ScriptHealth` before a decay repair; return `false` to veto it. Never called for a hard break. |

The next extraction through a decayed script, once the delay has passed, the budget allows it
and `ShouldRepair` agrees, calls the agent. Otherwise the extraction returns its data as usual and
the decay stays in `ScriptedExtraction<T>.Health`. The agent is told the health reasons (for example
`battery.capacityMah fill 48% (baseline 96%)`) and, per decayed field, a reference URL where it was last filled and
valid. `run_script` and `submit_script` run the draft on that page too and reject it, naming the
path, when a decayed field is still empty there. The result has `Source = Repaired` and
`Breakage.Failure = ScriptFailure.Decayed`. After a rewrite the baselines stay but the recent values are
cleared, so the new script is judged on its own pages; if the agent cannot write a script that fills
the fields, the extraction keeps its data and the repair is not attempted again within `RewriteWindow`.
Give the `ScriptHealthStore` and `ScriptStore` the same `TimeProvider` to test the delay.

## Consumer verdicts

Health is judged from the shape of the data, so it cannot see a result that is well formed but wrong: a
rate of 39 instead of 3.9, a duplicated record or an empty list. Only the application that uses the data
can tell. When it rejects an extraction, it reports that and the script counts as broken:

```csharp
var result = await extractor.ExtractAsync(url, schema, template, ct);
if (!Plausible(result.Data))
{
    extractor.ReportRejected(url, schema, template, "rate 39 is out of bounds");
}
```

`ReportRejected` (plus a typed `ReportRejected<T>(url, template, reason)` and an overload taking
`ScriptInputs`) finds the stored script for that key and:

- marks its health `Decayed` with the reason `rejected by consumer: <reason>` (`ScriptHealth.RejectedReason` carries
  the bare reason) and starts the decay clock, `DecayedSince`, if it was not running;
- removes the page from the script's verified pages, in a commit of its own;
- makes the next extraction through the script rewrite it, within [`RepairPolicy`](#repairing-decay):
  `MaxRewrites`, `RepairOnDecay`, `RepairDelay` and `ShouldRepair` all apply, and the agent is told the reason
  and given the script to patch. The result has `Source = Repaired` and `Breakage.Failure = ScriptFailure.Rejected`.

It returns `true` when a script was marked and `false`, changing nothing, when none is stored for that key. Reporting
again before the rewrite only replaces the reason, so it is safe to repeat; a blank reason throws `ArgumentException`
and a reason is kept to 1000 characters. When the repair is not allowed (budget spent, `RepairOnDecay` off, delay not
over, vetoed), the stored script keeps running and its health stays `Decayed`; the rewrite clears the verdict, so the
new script is judged on its own pages.

Sanare does not judge the rules and never accepts a rejected result on its own; deciding what is implausible stays
with the consumer. Report only a rejection that cannot be a real change in the data, because each report that is
followed by a rewrite spends one of the script's `MaxRewrites`.
