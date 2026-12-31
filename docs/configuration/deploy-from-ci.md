---
_description: "Deploy from a pipeline: build once, plan, approve, apply the same package (GitHub Actions, Azure DevOps), and a scheduled read-only check"
---

# Deploy from CI

This page runs `vela apply` from a pipeline instead of a developer machine. Credentials stay in the pipeline, an
approval is recorded by the CI platform, and what is deployed is the package that was built, tested and previewed in
the same run. It assumes the commands of [Plan and apply](../guides/plan-apply.md) and the options of
[Environments and CI](environments-secrets.md).

## The flow

One pipeline run on the main branch:

1. **Build and test** the solution once. The Release build writes each plugin package to `artifacts/`; the run keeps
   them as a pipeline artifact.
2. **Plan** against the target environment with those packages:
   `vela plan --strict --detailed-exitcode --out plan.json`. Exit `0` means there is nothing to deploy, `8` that there
   are changes, anything else fails the run. `plan.json` lists each package with its SHA-256 (`packages[].sha256`).
3. **Approve.** The apply job is bound to a protected environment (a GitHub environment with required reviewers, an
   Azure DevOps environment with an approval check). A reviewer reads the plan in the run, then approves.
4. **Apply** the same artifact, with the hashes of the plan:
   `vela apply --auto-approve --expect-sha256 <sha256>...`. `apply` refuses, before it connects, any package that is
   not one the plan previewed, such as a rebuild (a .NET rebuild is not byte-identical).

`apply` computes its changes again against the environment when it runs. The hash guarantees the package, not that
the environment is unchanged since the plan: when an approval waits a long time, run the pipeline again.

Pull requests run steps 1 and 2 only, as a preview, and never reach the apply job.

## Prerequisites

- **An identity for the pipeline.** An app registration (or a user-assigned managed identity) that the pipeline signs
  in as, with a federated credential so that no secret is stored. See Microsoft's guides for
  [GitHub Actions](https://learn.microsoft.com/azure/developer/github/connect-from-azure-openid-connect) and for an
  [Azure DevOps service connection](https://learn.microsoft.com/azure/devops/pipelines/library/connect-to-azure).
- **An application user in each target environment** for that identity, with a security role that can register
  plugins in the solution. See
  [Manage application users](https://learn.microsoft.com/power-platform/admin/manage-application-users).
- **The unmanaged solution** given to `--solution` exists in the environment.

The CLI then connects with `--url` alone: once the pipeline has signed in to Azure, the
[ambient Azure credential](authentication.md#ambient-azure-credential) picks the session up. A client secret works
too (see [Environments and CI](environments-secrets.md#pass-secrets-safely)), but a federated credential has no
secret to rotate or leak.

A step's secure configuration comes from the pipeline's secret store as `VELA_SECURE_CONFIG_<Name>`, on both the plan
and the apply step (see [Step secure configuration](environments-secrets.md#step-secure-configuration)).

Install the CLI at a pinned version, so that a pipeline run is reproducible. The examples install it in a local
folder (`--tool-path`), which needs no change to the agent's `PATH`.

## GitHub Actions

`.github/workflows/deploy.yml`. The plan job signs in with the federated credential of the `main` branch, the apply
job with the one of the `production` environment, which has required reviewers. Set the repository variables
`AZURE_CLIENT_ID` and `AZURE_TENANT_ID`.

```yaml
name: Deploy plugins

on:
  push:
    branches: [main]
  pull_request:

permissions:
  contents: read

env:
  DATAVERSE_URL: https://zava.crm.dynamics.com
  SOLUTION: ZavaSales
  VELA_VERSION: 0.0.0 # the Vela.Cli version to install

jobs:
  build:
    runs-on: windows-latest # the plugin tests target .NET Framework
    steps:
      - uses: actions/checkout@v4
      - uses: actions/setup-dotnet@v4
        with:
          dotnet-version: 10.0.x
      - run: dotnet build Zava.sln -c Release
      - run: dotnet test Zava.sln -c Release --no-build
      - uses: actions/upload-artifact@v4
        with:
          name: plugin-packages
          path: artifacts/*.nupkg

  plan:
    needs: build
    runs-on: ubuntu-latest
    permissions:
      contents: read
      id-token: write # federated sign-in
    outputs:
      changes: ${{ steps.plan.outputs.changes }}
    steps:
      - uses: actions/download-artifact@v4
        with:
          name: plugin-packages
          path: artifacts
      - uses: actions/setup-dotnet@v4
        with:
          dotnet-version: 10.0.x
      - run: dotnet tool install Vela.Cli --tool-path .tools --version "$VELA_VERSION"
      - uses: azure/login@v2
        with:
          client-id: ${{ vars.AZURE_CLIENT_ID }}
          tenant-id: ${{ vars.AZURE_TENANT_ID }}
          allow-no-subscriptions: true
      - id: plan
        shell: bash
        run: |
          set +e
          .tools/vela plan --packages-dir artifacts --solution "$SOLUTION" --url "$DATAVERSE_URL" \
            --strict --detailed-exitcode --out plan.json --verbose > /dev/null 2> plan.txt
          code=$?
          set -e
          { echo '```'; cat plan.txt; echo '```'; } >> "$GITHUB_STEP_SUMMARY"
          case $code in
            0) echo "changes=false" >> "$GITHUB_OUTPUT" ;;
            8) echo "changes=true" >> "$GITHUB_OUTPUT" ;;
            *) exit $code ;;
          esac
      - uses: actions/upload-artifact@v4
        with:
          name: plan
          path: plan.json

  apply:
    needs: plan
    if: github.event_name == 'push' && needs.plan.outputs.changes == 'true'
    runs-on: ubuntu-latest
    environment: production # required reviewers approve here
    permissions:
      contents: read
      id-token: write
    steps:
      - uses: actions/download-artifact@v4
        with:
          name: plugin-packages
          path: artifacts
      - uses: actions/download-artifact@v4
        with:
          name: plan
      - uses: actions/setup-dotnet@v4
        with:
          dotnet-version: 10.0.x
      - run: dotnet tool install Vela.Cli --tool-path .tools --version "$VELA_VERSION"
      - uses: azure/login@v2
        with:
          client-id: ${{ vars.AZURE_CLIENT_ID }}
          tenant-id: ${{ vars.AZURE_TENANT_ID }}
          allow-no-subscriptions: true
      - shell: bash
        run: |
          expected=()
          for hash in $(jq -r '.packages[].sha256' plan.json); do expected+=(--expect-sha256 "$hash"); done
          .tools/vela apply --packages-dir artifacts --solution "$SOLUTION" --url "$DATAVERSE_URL" \
            --auto-approve --strict "${expected[@]}" --out apply.json
```

The plan's summary (`--verbose` writes it to stderr while the JSON goes to the file) shows on the run's summary page,
where the reviewer reads it before approving. On a pull request, the `plan` job signs in with the federated credential
of `pull_request` events: give it its own app registration with read access only, or remove `pull_request` from `on`
to run the plan on `main` only.

## Azure DevOps

`azure-pipelines.yml`. `dataverse-wif` is an Azure Resource Manager service connection with workload identity
federation, and `production` an environment with an approval check.

```yaml
trigger:
  branches:
    include: [main]

variables:
  dataverseUrl: https://zava.crm.dynamics.com
  solution: ZavaSales
  velaVersion: 0.0.0 # the Vela.Cli version to install

stages:
  - stage: Build
    jobs:
      - job: Build
        pool:
          vmImage: windows-latest # the plugin tests target .NET Framework
        steps:
          - task: UseDotNet@2
            inputs:
              packageType: sdk
              version: 10.0.x
          - script: dotnet build Zava.sln -c Release
          - script: dotnet test Zava.sln -c Release --no-build
          - publish: artifacts
            artifact: plugin-packages

  - stage: Plan
    dependsOn: Build
    jobs:
      - job: Plan
        pool:
          vmImage: ubuntu-latest
        steps:
          - download: current
            artifact: plugin-packages
          - task: UseDotNet@2
            inputs:
              packageType: sdk
              version: 10.0.x
          - script: dotnet tool install Vela.Cli --tool-path .tools --version $(velaVersion)
          - task: AzureCLI@2
            name: plan
            inputs:
              azureSubscription: dataverse-wif
              scriptType: bash
              scriptLocation: inlineScript
              inlineScript: |
                set +e
                .tools/vela plan --packages-dir "$(Pipeline.Workspace)/plugin-packages" --solution "$(solution)" \
                  --url "$(dataverseUrl)" --strict --detailed-exitcode --out plan.json --verbose > /dev/null
                code=$?
                case $code in
                  0) echo "##vso[task.setvariable variable=changes;isOutput=true]false" ;;
                  8) echo "##vso[task.setvariable variable=changes;isOutput=true]true" ;;
                  *) exit $code ;;
                esac
          - publish: plan.json
            artifact: plan

  - stage: Apply
    dependsOn: Plan
    condition: and(succeeded(), eq(variables['Build.SourceBranch'], 'refs/heads/main'), eq(dependencies.Plan.outputs['Plan.plan.changes'], 'true'))
    jobs:
      - deployment: Apply
        environment: production # the approval check runs here
        pool:
          vmImage: ubuntu-latest
        strategy:
          runOnce:
            deploy:
              steps:
                - download: current
                  artifact: plugin-packages
                - download: current
                  artifact: plan
                - task: UseDotNet@2
                  inputs:
                    packageType: sdk
                    version: 10.0.x
                - script: dotnet tool install Vela.Cli --tool-path .tools --version $(velaVersion)
                - task: AzureCLI@2
                  inputs:
                    azureSubscription: dataverse-wif
                    scriptType: bash
                    scriptLocation: inlineScript
                    inlineScript: |
                      expected=()
                      for hash in $(jq -r '.packages[].sha256' "$(Pipeline.Workspace)/plan/plan.json"); do
                        expected+=(--expect-sha256 "$hash")
                      done
                      .tools/vela apply --packages-dir "$(Pipeline.Workspace)/plugin-packages" --solution "$(solution)" \
                        --url "$(dataverseUrl)" --auto-approve --strict "${expected[@]}" --out apply.json
```

The plan summary is in the log of the `plan` step. A pull request build validation policy that runs this pipeline
stops at the Plan stage: the Apply stage runs on `main` only.

## Signed packages

A package with a managed-identity plugin is signed after the build (see [Signing](../guides/signing.md)). Sign it in
the build job, before the artifact is kept: the plan and the apply then hash and deploy the signed package.

## A scheduled read-only check

The same identity, with a read-only role, can run the read-only commands on a schedule and keep their JSON as
artifacts. Each command fails the step on drift or error with its documented exit code
([Machine-readable output](../reference/machine-readable-output.md#exit-codes)):

```bash
vela models --verify --entities account,contact --url "$DATAVERSE_URL" --json > models.json   # 5: the models drifted
vela plan --packages-dir artifacts --solution "$SOLUTION" --url "$DATAVERSE_URL" \
  --detailed-exitcode --out plan.json > /dev/null                                             # 8: the environment differs from the packages
vela logs --errors --since 1d --url "$DATAVERSE_URL" --json > plugin-errors.json
vela logs --jobs --since 1d --url "$DATAVERSE_URL" --json > failed-jobs.json
```

In GitHub Actions, run them from a workflow with `on: schedule`, after the build job above. In Azure DevOps, use a
pipeline with a `schedules` trigger.
