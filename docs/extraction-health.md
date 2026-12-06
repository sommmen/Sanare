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
| `Decayed` | A field's fill or valid rate is `DropThreshold` or more below its baseline. |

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

## Where it is kept

`.sanare/health/<script-file>.health.json`, next to the script store and outside
its git repository, so a run makes no commit. For a store at another folder the
health lives in a sibling folder, or pass your own `ScriptHealthStore` to
`ScriptedExtractor`. Only rates, short value fingerprints and up to three
reference URLs per field are kept, never extracted text. Writes are atomic and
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