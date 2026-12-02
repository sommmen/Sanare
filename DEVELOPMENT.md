# Development

How to set up, run and contribute to Sanare. Work to be done is tracked in this
repository's GitHub issues, not in this file.

## Prerequisites

- .NET SDK 11.0 (pinned in [global.json](global.json), rolls forward to the
  latest feature band).
- To run the sample: a running OmniRoute gateway. The sample's build
  downloads the GitHub Copilot CLI that hosts the agent.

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
dotnet run --project samples/Sanare.Sample                # run the sample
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

The sample asks the agent for `1 + 1` and prints the answer.

## Contributing

Use [Conventional Commits](https://www.conventionalcommits.org/en/v1.0.0/) for
every commit message and pull request title. Open an issue before starting
substantial work.
