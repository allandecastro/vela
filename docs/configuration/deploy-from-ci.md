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
   not one the plan previewed, such as a rebuild.

`plan` compares each package with the one stored in the environment byte for byte, and a .NET rebuild is not
byte-identical. Every run that builds the packages again therefore plans a package update and exits `8`, even when
no plugin changed, so every push to the main branch reaches the approval. The reviewer reads the step and Custom API
operations to see what actually changes.

`apply` computes its changes again against the environment when it runs. The hash guarantees the package, not that
the environment is unchanged since the plan: when an approval waits a long time, run the pipeline again.

## Identities

Use two identities, each with a federated credential so that no secret is stored:

- **The plan identity** signs in for the plan job, on the main branch and on pull requests. Its application user needs
  to read what `apply` writes: the plugin registrations, the stored plugin packages, the step secure configurations
  and the solution components. Vela does not document a minimum security role for this.
- **The apply identity** signs in for the apply job only. Its application user has a role that can register plugins
  in the solution. Its only federated credential is the one of the protected environment, so no other job, branch or
  edited workflow can get a token for it without the approval.

With a single identity, the approval gates the apply job, not the identity: any job on the main branch could write to
the environment without a reviewer.

Microsoft's guides cover the setup: a federated credential for
[GitHub Actions](https://learn.microsoft.com/azure/developer/github/connect-from-azure-openid-connect), an
[Azure DevOps service connection](https://learn.microsoft.com/azure/devops/pipelines/library/connect-to-azure), and
[application users](https://learn.microsoft.com/power-platform/admin/manage-application-users) in each environment.
The unmanaged solution given to `--solution` must exist in the environment.

The CLI then connects with `--url` alone: once the pipeline has signed in to Azure, the
[ambient Azure credential](authentication.md#ambient-azure-credential) picks the session up. A client secret works
too (see [Environments and CI](environments-secrets.md#pass-secrets-safely)), but a federated credential has no
secret to rotate or leak.

`vela plan` loads the plugin assemblies to read their registrations, which runs plugin code. On a pull request that is
the pull request's code, in a job that holds the plan identity's session: one more reason to keep that identity
away from write access.

A step's secure configuration comes from the pipeline's secret store as `VELA_SECURE_CONFIG_<Name>`, on both the plan
and the apply step (see [Step secure configuration](environments-secrets.md#step-secure-configuration)).

Install the CLI at a pinned version, so that a pipeline run is reproducible. The examples install it in a local
folder (`--tool-path`), which needs no change to the agent's `PATH`. Replace `x.y.z` with the version you use.

## GitHub Actions

`.github/workflows/deploy.yml`. Set the repository variables `AZURE_TENANT_ID`, `AZURE_PLAN_CLIENT_ID` (federated
credentials for the `main` branch and for pull requests) and `AZURE_APPLY_CLIENT_ID` (a federated credential for the
`production` environment). Give the `production` environment required reviewers; see
[Managing environments for deployment][gh-environments].

[gh-environments]: https://docs.github.com/actions/how-tos/deploy/configure-and-manage-deployments/manage-environments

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
  VELA_VERSION: x.y.z # the Vela.Cli version to install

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
          if-no-files-found: error

  plan:
    needs: build
    # pull requests from forks get no federated token
    if: github.event_name == 'push' || github.event.pull_request.head.repo.full_name == github.repository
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
          client-id: ${{ vars.AZURE_PLAN_CLIENT_ID }}
          tenant-id: ${{ vars.AZURE_TENANT_ID }}
          allow-no-subscriptions: true
      - id: plan
        shell: bash
        run: |
          set +e
          .tools/vela plan --packages-dir artifacts --solution "$SOLUTION" --url "$DATAVERSE_URL" \
            --strict --detailed-exitcode --out plan.json --verbose 2> plan.txt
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
          client-id: ${{ vars.AZURE_APPLY_CLIENT_ID }}
          tenant-id: ${{ vars.AZURE_TENANT_ID }}
          allow-no-subscriptions: true
      - shell: bash
        run: |
          mapfile -t hashes < <(jq -er '.packages[].sha256' plan.json)
          (( ${#hashes[@]} > 0 )) || { echo "plan.json lists no package" >&2; exit 1; }
          expected=()
          for hash in "${hashes[@]}"; do expected+=(--expect-sha256 "$hash"); done
          .tools/vela apply --packages-dir artifacts --solution "$SOLUTION" --url "$DATAVERSE_URL" \
            --auto-approve --strict "${expected[@]}" --out apply.json
      - uses: actions/upload-artifact@v4
        if: always()
        with:
          name: apply
          path: apply.json
```

The plan summary (`--verbose` writes it to stderr while the JSON goes to the file) shows on the run's summary page,
where the reviewer reads it before approving. The apply check stops the job when `plan.json` lists no package, so a
missing or wrong file can never run `apply` without `--expect-sha256`. `apply.json` is kept even when the apply
fails: after a partial apply (exit `7`), it lists what landed.

## Azure DevOps

`azure-pipelines.yml`. `dataverse-plan` and `dataverse-apply` are Azure Resource Manager service connections with
workload identity federation, for the plan identity and the apply identity. `production` is an environment with an
approval check; see
[Pipeline deployment approvals](https://learn.microsoft.com/azure/devops/pipelines/process/approvals).
A pull request build runs the YAML of the pull request's branch, so the environment's check protects the Apply stage
only: protect `dataverse-apply` with its own approval or branch control check too.

```yaml
trigger:
  branches:
    include: [main]

variables:
  dataverseUrl: https://zava.crm.dynamics.com
  solution: ZavaSales
  velaVersion: x.y.z # the Vela.Cli version to install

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
              azureSubscription: dataverse-plan
              scriptType: bash
              scriptLocation: inlineScript
              inlineScript: |
                set +e
                .tools/vela plan --packages-dir "$(Pipeline.Workspace)/plugin-packages" \
                  --solution "$(solution)" --url "$(dataverseUrl)" \
                  --strict --detailed-exitcode --out plan.json --verbose 2> plan.txt
                code=$?
                { echo '```'; cat plan.txt; echo '```'; } > plan.md
                echo "##vso[task.uploadsummary]$PWD/plan.md"
                case $code in
                  0) echo "##vso[task.setvariable variable=changes;isOutput=true]false" ;;
                  8) echo "##vso[task.setvariable variable=changes;isOutput=true]true" ;;
                  *) exit $code ;;
                esac
          - publish: plan.json
            artifact: plan

  - stage: Apply
    dependsOn: Plan
    condition: >-
      and(succeeded(),
          eq(variables['Build.SourceBranch'], 'refs/heads/main'),
          eq(dependencies.Plan.outputs['Plan.plan.changes'], 'true'))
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
                    azureSubscription: dataverse-apply
                    scriptType: bash
                    scriptLocation: inlineScript
                    inlineScript: |
                      set -e
                      plan="$(Pipeline.Workspace)/plan/plan.json"
                      mapfile -t hashes < <(jq -er '.packages[].sha256' "$plan")
                      (( ${#hashes[@]} > 0 )) || { echo "plan.json lists no package" >&2; exit 1; }
                      expected=()
                      for hash in "${hashes[@]}"; do expected+=(--expect-sha256 "$hash"); done
                      .tools/vela apply --packages-dir "$(Pipeline.Workspace)/plugin-packages" \
                        --solution "$(solution)" --url "$(dataverseUrl)" \
                        --auto-approve --strict "${expected[@]}" --out apply.json
                - publish: apply.json
                  artifact: apply
                  condition: always()
```

The plan summary is attached to the run's summary page. A pull request build validation policy that runs this
pipeline stops at the Plan stage: the Apply stage runs on `main` only.

## Signed packages

A package with a managed-identity plugin is signed after the build (see [Signing](../guides/signing.md)). The
signing step that `vela init --managed-identity` generates does not run in CI (it is skipped when `GITHUB_ACTIONS` or
`TF_BUILD` is set), so add a `vela sign` step to the build job, before the artifact is kept, with the certificate in
the pipeline's secret store:

```bash
vela sign --package artifacts/zava_Zava.Integrations.1.0.0.nupkg --pfx-base64-env PFX_B64 --pfx-password-env PFX_PW
```

The plan and the apply then hash and deploy the signed package. To link the package to its managed identity, pass
`--managed-identity <managedidentityid>` to `apply` (see [Managed identity](../guides/managed-identity.md)).

## A scheduled read-only check

The plan identity can run read-only commands on a schedule and keep their JSON as artifacts. The job checks out the
repository and runs from the solution root, where `vela models --verify` finds the generated models:

```bash
# exit 5 when the committed models no longer match the environment
vela models --verify --entities account,contact --url "$DATAVERSE_URL" --json > models.json
# collect the plug-in errors and the failed system jobs of the last day (exit 0 whatever they contain)
vela logs --errors --since 1d --url "$DATAVERSE_URL" --json > plugin-errors.json
vela logs --jobs --since 1d --url "$DATAVERSE_URL" --json > failed-jobs.json
```

`vela logs` exits `0` when it finds entries; to fail the step on them, test the JSON (for example with `jq -e`) on
the field described in [Machine-readable output](../reference/machine-readable-output.md). `vela plan` is not part
of the check: against a rebuilt package it always reports the package as changed.

In GitHub Actions, run them from a workflow with `on: schedule`. In Azure DevOps, use a pipeline with a `schedules`
trigger.
