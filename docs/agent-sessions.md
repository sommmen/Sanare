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

## Not built yet

Standard logging (`ILogger`) and OpenTelemetry tracing of the agent are not part of this first slice; the transcript
file is the only sink. They are tracked on [#135](https://github.com/sommmen/Sanare/issues/135).
