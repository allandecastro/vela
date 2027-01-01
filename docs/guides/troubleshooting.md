---
_description: "Fixes for common errors, in the order you meet them"
---

# Troubleshooting

This page lists the errors you are most likely to meet with Vela, in the order you meet them (writing code,
generating code, building, deploying, running), with their cause and fix. Each issue has its own heading, so you can
link to it. Exit codes are those of the [vela CLI](cli-overview.md#output-and-exit-codes). For questions that are not errors,
see the [FAQ](../reference/faq.md).

## A step handler does not compile or does not bind

Bind it by method group (`.Handle(OnUpdated)`) and give it the step's context: the generated `OnUpdatedContext`, or
the message context such as `IUpdatePostContext<TEntity>` (`ILocalPluginContext` for an `OnMessage<TMarker>()`
step). [VELA015](../reference/analyzers.md#vela015) names the expected type. A generated context also needs the
plugin class to be `partial` ([VELA014](../reference/analyzers.md#vela014)).

## A Create or Update step does not build

It needs `FilterOn(...)` ([VELA020](../reference/analyzers.md#vela020)).

## `WithPreImage` or `WithPostImage` does not compile

The message or stage has no such image, and the error (CS0619) says why. Create and CreateMultiple have no pre-image:
read the Target, or capture a post-image at PostOperation. A post-image is captured at PostOperation only. Delete has
no post-image: capture a pre-image. The table is under [Images](plugins.md#images). A CS1061 instead means the file
does not import `Vela.Plugin`, which holds these errors, the call comes before `Sync()` / `Async()`, or it is a
subordinate image (`WithSubordinatePreImage` / `WithSubordinatePostImage`, Merge only).

## `Custom API '...' can only call RegisterCustomApi(uniqueName, handler) inside RegisterCustomApi()`

Call `RegisterCustomApi("name", handler)` only from your `RegisterCustomApi()` override.

## `--entity 'account': no early-bound model was found ...` (exit 2)

`--entity` takes the model class (`Account`) or the table logical name (`account`). A logical name is mapped to the
class through the generated model, so it needs one: run [`vela models`](models.md) first, or pass the class name.

## `... requires --prefix <publisherprefix>` (exit 2) on `vela add customapi`

Pass the publisher prefix of the target solution. `PROJECT.md` records it, and
`vela solution show <solution> --json` prints it. See [Add a component (`vela add`)](add.md).

## `dotnet build` fails because the `.nupkg` is used by another process

The message is `The process cannot access the file '...<Plugin>.1.0.0.nupkg' because it is being used by another
process`. One likely cause is a test project's `ProjectReference` to the plugin project (test projects scaffolded
before the `net10.0` layout have one) building the plugin project a second time (in Debug) alongside the solution's
Release build, with both packing into the same file. A binary log (`dotnet build -bl`) shows
whether the plugin project was built twice. If so, add
`<ShouldUnsetParentConfigurationAndPlatform>false</ShouldUnsetParentConfigurationAndPlatform>` to the test project's
`<PropertyGroup>` (projects scaffolded by `vela init` already set it). Otherwise, look for concurrent builds or
another process (an IDE, an antivirus scan) holding the file.

## `plan` or `apply` fails with `No assemblies found in package` (exit 4)

Build the package with `dotnet build -c Release`, not `dotnet pack` alone: a pack without a prior build produces a
package with no assembly (`NU5128`).

## `vela plan requires --solution <uniquename>` (exit 2)

Pass `--solution <uniqueName>`, the existing solution the packages deploy into (`--interactive` prompts for it). The
CLI never reads `PROJECT.md`, which records it. Dataverse imports a plugin package only when its name carries the
solution publisher's prefix, and Vela takes the prefix from that solution. See [Plan and apply](plan-apply.md).

## `Solution '...' is managed in ...` or `Solution not found` (exit 4)

The connection points at an environment where the `--solution` solution is managed (a test or production
environment that imported it) or does not exist. Connect to the development environment that holds the unmanaged
solution. Nothing was written. See [Plan and apply](plan-apply.md).

## `Custom API '...' must start with the solution publisher prefix` (exit 4)

A Custom API the run would create or update has a unique name without the publisher prefix of the `--solution`
solution. Rename it as the message suggests (`DoThing` under prefix `acme`: `acme_DoThing`), or target the solution
of the matching publisher. `plan` and `apply` stop on it before any write, so nothing was written. See
[Plan and apply](plan-apply.md#errors-that-stop-the-preview).

## `Dataverse message not found` or `no message filter exists for entity` (exit 4)

A step the run would create or update names a message the environment does not have, or a table that message has no
filter for. Check the message and the table of the step: for a step on a Custom API, that its unique name matches a
Custom API of the package or of the environment, and for a step on a table, that the message supports it. `plan` and `apply` stop
on it before any write, so nothing was written. A step on a Custom API that the same run creates is not affected. See
[Plan and apply](plan-apply.md#errors-that-stop-the-preview).

## `Plugin package '...' changes its set of assemblies` (exit 4)

The local package builds a plugin assembly the deployed package does not have, or no longer builds one it has: the
plugins project's `<AssemblyName>` changed, for example. An existing plugin package keeps the assemblies it was created
with, so `plan` and `apply` stop before any write. Set `<AssemblyName>` back to the name the environment has, or delete
the steps on the package's plugin types and the package, then run `apply` again. See
[Rename the plugin assembly](plan-apply.md#rename-the-plugin-assembly).

## `The plugin package update removes plugin type '...'` (exit 4)

The package no longer contains a plugin type that is registered in the environment (its class was deleted or renamed),
and steps that Vela does not manage are still registered on it, for example steps added
with the Plugin Registration Tool. Dataverse does not remove a plugin type that has steps, even disabled ones, so the
package update would fail. The message names each plugin type and its steps. Delete those steps, or register them on
another plugin type, then run `plan` again. `plan` and `apply` stop on it before any write, so nothing was written.
Vela's own steps on that type do not block the run: `apply` deletes them before the package update. See
[Plan and apply](plan-apply.md#errors-that-stop-the-preview).

## `plan` shows no changes

Check the `.nupkg` path or `--packages-dir`, the package version, and the environment you connect to.
`--packages-dir` takes the newest version of each package id in the folder.

## `apply` does nothing after a code change

The `.nupkg` may be stale: an incremental build does not always re-run `GeneratePackageOnBuild`. Vela.Plugins'
build targets delete the package before each build of a plugin-package project, unless the project sets
`VelaPluginPackageDefaults` to `false`. Otherwise, rebuild cleanly (`dotnet clean`, then `dotnet build -c Release`)
and run `plan` again.

## `apply` fails with `Plugin type not found in Dataverse after the plugin package publish`

After it publishes the plugin package, `apply` waits up to 60 seconds for the plugin type rows that the planned steps
and Custom APIs need to appear in Dataverse. When a type is still missing, it stops with this message, which names
the missing types, before registering any step or Custom API on them.

- Check that each named type is a class of the package's assembly, under that full name. A stale package can miss a
  class you just added: rebuild cleanly (`dotnet clean`, then `dotnet build -c Release`) and run `plan` again.
- Run `apply` again: every operation is idempotent, and a type that Dataverse exposed after the wait is then found.

This wait only covers the registration rows. It does not mean that the first executions after the deployment
already run the new code (see the next entry).

For how Dataverse imports and updates a plugin package, see
[plugin packages on Microsoft Learn](https://learn.microsoft.com/power-platform/developer/howto/cli-create-package).

## At run time: "The plug-in type could not be found in the plug-in assembly"

In the first seconds after a deployment, Dataverse can still run the previous build of a plugin package: an
execution can run the previous code, and a step just registered on a newly added class can fail with this error.

- Run the operation again after a few seconds.
- Bumping the assembly version does not change this: the version of a plugin package or assembly is not a factor in
  how Dataverse upgrades it (see
  [Update a plug-in package](https://learn.microsoft.com/power-platform/developer/howto/cli-create-package#update-a-plug-in-package)).
- In CI, a pipeline that runs tests against Dataverse right after `vela apply` should add a short pause before them.

If the error persists beyond about a minute, the cause is something else: check that the deployed package contains
the class under that full name, and run `vela plan` to compare it with the environment. See
[Build and package plug-in code](https://learn.microsoft.com/power-apps/developer/data-platform/build-and-package).

## `apply` fails partway (exit 7)

The resume report on stderr lists what completed. With `--json` or `--out`, the `failure` object of the
`apply-failed` document holds the same lists (see
[Machine-readable output](../reference/machine-readable-output.md#plan-and-apply)). Every operation is idempotent: fix
the cause and run `apply` again.

## The step does not fire, or you need its trace

Read the trace log with [`vela logs`](cli-overview.md#reading-execution-logs-vela-logs) (`vela logs --errors --since 1h -i`),
or the failed system jobs of an asynchronous step with `vela logs --jobs`. Trace logging must be
[enabled on the environment](https://learn.microsoft.com/power-apps/developer/data-platform/logging-tracing#enable-trace-logging).
