# Extraction health

A stored script keeps returning data after a site changes, just less of it or
worse. Health tells you when that happens, before anyone reads the data.
It detects decay only; re-authoring a decayed script is separate work.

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
unfilled. The existing `ExpectedFields` guard is unchanged.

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
