# Development

How to build, test, and contribute to Sanare.

## Running locally

```powershell
dotnet build Sanare.slnx
dotnet test Sanare.slnx
dotnet format Sanare.slnx --verify-no-changes
```

Requires the .NET SDK pinned in `global.json` (10.0.401, rolling forward to a newer 10.0 feature band). See [README.md](README.md) for the current architecture
and scope of the v0.1 foundation.

`dotnet pack -c Release` packs the four `src/` libraries (versions come from Nerdbank.GitVersioning via `version.json`; there is no publish workflow yet).

## Build output

Every project builds into the git-ignored `.a/` folder at the repository root
(`UseArtifactsOutput`, see `Directory.Build.props`): `.a/bin/<Project>/<config>`,
`.a/obj/<Project>/<config>` and `.a/publish/<Project>/<config>`, with a lower-case
configuration and no target framework segment. A clean build is "delete `.a`".

## Branch protection

The `main` ruleset requires exactly the `ci` check. The `ci` job in `.github/workflows/ci.yml` rolls up the `Build and Test (.NET)` job, which stays as the job that does the work.

## Planned work

Open work is tracked in [GitHub issues](https://github.com/sommmen/Sanare/issues).
