---
_description: "The mutation gates, their thresholds and how to run an area locally"
---

# Mutation testing

This page explains how Vela uses mutation testing (Stryker.NET) to guard its correctness-critical code: what the
`mutation.yml` workflow gates, the measure-first policy behind each threshold, how to run an area locally, and the
current scores.

A mutant is a small deliberate change to the code. A surviving mutant means the tests still passed with the code
broken, so the mutation score is a sharper regression signal than branch coverage. For the coverage gate and the
build commands, see [Contributing](../contributing/index.md); for the project layout, see
[Architecture](architecture.md).

## What the gates cover

Two gate families guard the correctness-critical code, and both follow the same policy:

- **Branch coverage** (`ci.yml`): the diff engine, the analyzers, the code fixes, the in-memory harness and the
  plugin runtime (`Vela.Plugins`).
- **Mutation score** (`mutation.yml`, Stryker.NET): the diff engine and normalizer, the harness query core, store,
  pipeline and security model, the CLI cores, the analyzers and the plugin runtime (see
  [the table below](#gated-areas-and-scores)).

Each mutation-gated core is an **area**:

- `tests/stryker/areas.json` lists the areas: the test project each runs from, its timeout in minutes, and the
  source paths it covers.
- `tests/stryker/<area>.yml` is the area's Stryker configuration: the files it mutates, its thresholds, and why they
  sit where they do.

Stryker is pinned in `.config/dotnet-tools.json`, so a new Stryker release cannot move the scores by itself.

## How the workflow runs

The workflow has two modes. Each run reports into the job summary, lists the surviving mutants in the job log, and
uploads an HTML report.

- **Weekly (Mondays) and on demand:** every area on all of its files, gated by the area's `break` threshold. A
  manual run can name the areas to run with the `areas` input:
  `gh workflow run mutation.yml -f areas=analyzers,plugins-steps`.
- **On a pull request** that touches `src/`, `tests/stryker/`, `.config/dotnet-tools.json` or the workflow: only the
  areas whose files the pull request changes, and only the mutants in the changed files (`--since:main`), gated at
  the **80** floor. An incremental run scores a handful of mutants, so it is gated at the floor rather than at the
  area's own threshold. A `plan` job picks the areas with `tests/stryker/select-areas.ps1`. A pull request that
  changes the shared setup (`areas.json`, the selector, `mutation.yml` or `.config/dotnet-tools.json`) runs every
  area.

Every job runs on a GitHub-hosted Windows runner (`windows-latest`, like `ci.yml`), because the `net462` projects
build only on Windows. Each area is its own job, so the areas run in parallel. When the `WINDOWS_RUNNER` repository
variable names another runner (e.g. a self-hosted one), the jobs run there instead and pull requests from forks are
skipped.

## Policy: measure first, then ratchet

The gate detects regressions. It is not a target to write tests for.

- **80% is the floor.** Every gated area measures at least 80%, and no threshold is ever set below 80.
- **Measure first, then gate about 2 points below.** Each area is measured before its threshold is set. The
  enforced `break` is then pinned about 2 points under the measured score: it catches regressions without failing on
  timing variance, and it is raised as the score rises. An area measured less than 2 points above the floor is
  gated at 80.
- **Work-in-progress code is excluded, not counted.** A preview feature that is not mutation-gated yet (today, the
  web-resource code of the CLI) is wrapped in `// Stryker disable all : <reason>` ... `// Stryker restore all`.

When a run dips under its threshold, kill a surviving mutant (or add the missing test) to lift the score; do not
lower the gate. Many remaining survivors are equivalent mutants (exception-message strings, never-null or
never-empty edges, culture and version fallbacks). Kill the real ones, and do not chase message-text assertions.

## Run an area locally

Stryker builds `net462` projects only on Windows, so the harness and plugin-runtime areas run only on Windows. Their
projects also target `net10.0`; `mutation.yml` creates a `.vela-net462-only` file at the repository root, which makes
them build `net462` only (see `Directory.Build.props`), so mutation is measured on the sandbox's framework. Create it
too for a local run, and delete it afterwards. The
`net10.0` areas (the CLI cores and the analyzers) run anywhere. Run an area from its test project directory with its
configuration, or narrow it to one file:

```powershell
dotnet tool restore
cd tests/Vela.Cli.Tests
dotnet tool run dotnet-stryker --config-file ../stryker/diff-engine.yml
dotnet tool run dotnet-stryker --config-file ../stryker/cli-steps.yml --mutate "**/DataverseRegistration.Steps.cs" --break-at 0
# What a pull request runs: only the files changed since main
dotnet tool run dotnet-stryker --config-file ../stryker/diff-engine.yml --since:main --break-at 80
```

To add an area, add its `tests/stryker/<area>.yml` and its row in `tests/stryker/areas.json`, then measure it before
you choose its `break`.

## Gated areas and scores

Scores come from the weekly run of 2026-11-23 on the self-hosted Windows runner (every area on all of its files),
unless noted. The weekly runs of 2026-12-14, -21 and -28 ran on GitHub-hosted runners.

| Area | Code mutated | Score | `break` |
| --- | --- | --- | --- |
| `diff-engine` | `DiffEngine` and `DefinitionNormalizer` | 86.7% | 85 |
| `harness-query` | `InMemoryQueryEngine`, `FetchXmlParser`, `EntityValues` | 93.7% | 92 |
| `security-enforcement` | `InMemoryOrganizationService.Security.cs` | 84.4% | 82 |
| `security-harness` | `Security/SecurityModel.cs` and its partials, `SecurityConfiguration.cs`, `SharingTable.cs`, `AccessTeamGrants.cs`, `Fakes/OneToManyRegistry.cs` | 87.9% | 87 |
| `cli-apply` | `DataverseRegistration.Apply.cs`, its `Apply.*.cs` partials, `PluginTypeRemoval.cs` and `PackageAssemblySet.cs` (web resources excluded) | 84.3% | 81 |
| `cli-customapi` | `DataverseRegistration.CustomApi.cs` | 100% (2026-12-31, after the tests of #680; 80.8% before) | 98 |
| `cli-reader` | `DataverseRegistration.cs` | 87.2% | 84 |
| `cli-steps` | `DataverseRegistration.Steps.cs` | 90.5% | 88 |
| `cli-scanner` | `PackageScanner.cs` | 84.2% (2026-10-11; the 2026-11-23 job hit its timeout) | 82 |
| `security-cli` | `RoleGenerator.cs` and `RolePrivilegeMapper.cs` | 90.3% | 85 |
| `analyzers` | the `Vela.Analyzers` project (rules and image projection generator), except the files it links from `Vela.Plugins` (`StepImageRules.cs`, `SdkMessageNames.cs`) | 87.2% (2026-12-28; 87.2% to 87.7% since 2026-12-14) | 85 |
| `plugins-steps` | `Vela.Plugins/Steps`, except the generated `StepApi.cs` / `StepBuilder.Impl.cs` and the `SdkMessageNames.cs` data table | 84.5% (2026-12-28; 84.5% to 85.3% since 2026-12-14) | 82 |
| `plugins-context` | `Vela.Plugins/Context` | 92.0% | 89 |
| `plugins-services` | `Vela.Plugins/DI`, `Caching`, `Localization` | 86.1% | 84 |
| `plugins-runtime` | `Vela.Plugins/Plugin` (`PluginBase`, `EntityPluginBase`, handler invocation) and `Retry` | 89.5% (2026-12-02) | 88 |
| `harness-store` | `InMemoryOrganizationService.cs` and its message-family partials (the store core; not `.Security.cs` or `.ReadShape.cs`), and `BaseCurrencyApplier.cs` | 88.0% | 87 |
| `harness-pipeline` | `PluginPipeline.cs`, `.Stages.cs`, `.Execution.cs` | 98.3% (2026-12-31, after the tests of #682; 93.8% before) | 96 |

Notes on the scores:

- **`analyzers` completed its first full run on 2026-11-30** (in about 4 hours of its 360 minutes, on a
  GitHub-hosted runner), at 74.02%: the area also mutated `SdkMessageNames.cs`, the request-name table that
  `Vela.Analyzers` links from `Vela.Plugins` and `plugins-steps` excludes, and 359 of its 374 mutants are string
  literals no test pins short of restating the table. The area now excludes it too: 85.3%, in about an hour then; the December runs took about two hours. Its 2026-10-11 and 2026-11-23 jobs had timed out. `diff-engine` (done in 28 of its 30 minutes) went to 60, and so
  did `cli-scanner`, whose 2026-11-23 jobs hit their 30 minutes (the Debug build and the initial run of the 2,265 CLI
  tests take about 5 of them).
- **`plugins-runtime` measured 87.94% on 2026-11-30**, under its `break`: the scoped-service disposal had landed
  without tests for five survivors of the handler reports and the retry delays. With them, 89.5%.
- **The `net462` areas** (the harness, security and plugin-runtime areas) are measured only on Windows.
- **Some CLI methods are excluded** with a `// Stryker disable all` block where a real `ServiceClient` cannot run
  offline (the live-connection methods of `cli-reader`).
- **The diff engine runs** surfaced and fixed an unasserted diff ordering, and pinned every normalized field value.
- **`plugins-runtime`, `harness-store` and `harness-pipeline`** measured 66.7% to 71.3% on a first Windows run,
  before their mutation tests landed. The full run above has them at 89.9% to 95.2%.
