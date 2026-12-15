# Script repository and agent sessions

`ScriptStore` keeps every authored extraction script in a local git repository, and `SessionLog` keeps one plain
transcript per agent authoring or repair run next to it. A maintainer can read a script's history, find the agent
session behind any commit and read what the agent said and did, how long it took and what it cost.

## The script repository

- The default folder is `.sanare/scripts` (`ScriptStore.DefaultDirectory`), relative to the working directory, or the
  `--store <dir>` of the samples. `ScriptStore.Directory` is the resolved path, and the samples print it.
- It is a normal non-bare repository with a working tree and a `.git` folder. Open the folder in VS Code or any git UI,
  or run `git -C .sanare/scripts log --stat`.
- Commits are authored by `Sanare <sanare@localhost>`. Subjects are `Add script for ...`, `Rewrite script for ...`,
  `Verify script on ...`, `Refresh verification of script for ...`, `Remove script for ...` and `Prune N unused script(s)`.
- The host project's git should ignore `.sanare/` (this repository's `.gitignore` does); the scripts are generated.
- With a remote, every write merges and pushes the scripts, so another machine sees the same history. Open a bare
  remote by cloning it (`git clone <remote> scripts-view`) and opening the clone, or read it with
  `git --git-dir=<remote> log --stat`. Transcripts are never synced; see below.

## Linking a commit to its session

A script written by an agent run has one extra line at the end of its commit message body; the subject is unchanged:

```text
Rewrite script for shop.example/products/**

The previous script broke on https://shop.example/products/1: NoData: ...

Verified on https://shop.example/products/1

Sanare-Session: 20261211T094512Z-3f9a1c7e
```

`git -C .sanare/scripts log -1 --format=%B` shows it, and `ScriptRevision.SessionId` (from
`ScriptStore.History`) exposes it. Verification-only commits carry no session. `ScriptedExtraction<T>.SessionId`,
`AuthoredScript.SessionId` and `ScriptAuthoringException.SessionId` carry the id of the run. A session id is
`yyyyMMddTHHmmssZ-<8 hex>`: UTC start time, so ids sort by time, and a random suffix.

## Transcripts

Each run writes `<id>.jsonl` to `ScriptStore.DefaultSessionDirectory`: a `sessions` folder next to a store named
`scripts` (so `.sanare/sessions`), otherwise `<store folder>.sessions`. The folder is outside the repository, so a run
never adds a commit or a merge, and it stays on the machine. A failed or cancelled run, which has no commit, still
leaves its transcript, and `ScriptAuthoringException.SessionId` names it.

Use another folder or other limits by passing a `SessionLog` to `ExtractionScriptAuthor`:

```csharp
var sessions = new SessionLog(".sanare/sessions", new SessionLogOptions { MaxSessions = 50 });
var author = new ExtractionScriptAuthor(agents, browser, runner, sessions);
```

`SessionLog.None` records nothing, and so does `MaxSessions = 0`; runs still get a session id.

### Format

One JSON object per line, flushed as it is written. Every line has a `type` and, except the first, a time `t`.

| `type` | Fields |
| --- | --- |
| `session` | `id`, `url`, `schemaHash`, `startedAt`, `model`, `sanareVersion`, `reason` (why the old script broke, when repairing) |
| `prompt` | `text` |
| `assistant` | `text` |
| `tool_call` | `name`, `source`, `callId`, `arguments` |
| `tool_result` | `name`, `source`, `callId`, `outcome`, `elapsedMs`, `result` |
| `draft` | `tool`, `outcome`, `script`: the script of each `run_script` and `submit_script` call |
| `usage` | `inputTokens`, `outputTokens`, `totalTokens` |
| `truncated` | `maxBytes`: the file cap was reached, so later detail was dropped |
| `end` | `outcome` (`accepted`, `failed` or `cancelled`), `elapsedMs`, `error` |

- `source` is `host` for the `run_script` and `submit_script` tools Sanare runs itself, which are recorded as they
  happen, with exact timings and the outcome (`ok`, `failed`, `rejected` or `blocked`; `accepted` for the draft that
  was accepted). It is `harness` for the tools the harness runs, such as agent-browser, which are read from the agent's
  response messages after the run; their call and result times are the harness's event times.
- `assistant` messages and `usage` also come from the response after the run, so they appear after the host events,
  and a run that is cancelled or throws before the response returns has host events only.
- The `end` event is written in a `finally`, so every transcript ends with it unless the process was killed.

### Limits

| Option (`SessionLogOptions`) | Default | Effect |
| --- | --- | --- |
| `MaxSessions` | 200 | Keeps the newest transcripts; older ones are deleted when a new session starts. `0` disables transcripts. |
| `MaxFieldBytes` | 16 KB | Longest text field (prompt, message, tool arguments or result, script); the rest becomes `[truncated N bytes]`. |
| `MaxTranscriptBytes` | 2 MB | After this a single `truncated` event is written and only the `end` event follows. |

`SessionLog.Prune(age)` deletes transcripts of sessions that started longer ago, and the sample's
`store prune <days> --sessions` calls it next to `ScriptStore.Prune`. Pruning scripts never touches transcripts
otherwise, so a transcript can outlive its script until `MaxSessions` removes it.

## Logging and tracing

The transcript is one sink. Standard logging and OpenTelemetry tracing are separate opt-ins that work with
`SessionLog.None` too, and neither is on unless you set it: with no `LoggerFactory` set nothing is logged, whatever
other loggers the host has configured, and with `EnableOpenTelemetry` off no activity is created.

```csharp
using var loggers = LoggerFactory.Create(builder => builder.AddConsole().SetMinimumLevel(LogLevel.Debug));
var author = new ExtractionScriptAuthor(agents, browser, runner, SessionLog.None)
{
    LoggerFactory = loggers,
    EnableOpenTelemetry = true,
};
```

`LoggerFactory` is a `Microsoft.Extensions.Logging.ILoggerFactory`; Sanare references only the logging abstractions, so
the host picks and references the providers. Each run logs under the category
`Sanare.Scripting.ExtractionScriptAuthor` and carries the same session id as the transcript, so a log line and a
transcript, a commit's `Sanare-Session` line and `AuthoredScript.SessionId` all name one run. A `ScriptedExtractor`
has no logger of its own; it logs through the author it was given.

| Level | Event |
| --- | --- |
| Information | Session started (session id and the page's host only), session ended (`accepted`, `failed` or `cancelled`, and elapsed ms; logged once, also on failure and cancellation) and token usage (input, output and total, when the harness reports them) |
| Warning | A `run_script` or `submit_script` call that was `rejected` or `blocked` (tool name and that category only) |
| Debug | Every tool call: the host tools `run_script` and `submit_script` as they run, and the harness's own tools, such as agent-browser, read from the response after the run (the name and `host` or `harness` only) |

Never logged, at any level: the full URL (only its host), the script or a draft, the prompt, the schema, caller input values
or files, tool arguments or results, rejection or failure text, and exception messages or exception objects. These can
hold page content or caller secrets; the transcript is where a maintainer opts into them.

`EnableOpenTelemetry = true` wraps the agent with Microsoft Agent Framework's OpenTelemetry instrumentation under the
activity source `Sanare`; the library adds no OpenTelemetry package and creates no exporter, so the host owns both:

```csharp
using var tracing = Sdk.CreateTracerProviderBuilder()
    .AddSource("Sanare")
    .AddOtlpExporter()
    .Build();
```

The instrumentation records spans for the agent run and, where the agent exposes them, its model calls and tool calls,
with metadata such as the model and tool names. Sensitive data capture stays off, so message content is not added to the
spans. What a Copilot-harness agent adds to those spans has not been checked against a live gateway; the offline tests
only cover an agent over a chat client.