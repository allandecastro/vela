---
_description: "Install the vela CLI and the prerequisites: the .NET 10 SDK and an existing unmanaged solution"
---

# Install

This page installs the `vela` CLI and lists what you need to build, test and deploy a Vela plugin. `Vela.Cli` is a
.NET global tool that exposes the **`vela`** command. The libraries (`Vela.Plugins`, `Vela.Testing`) are NuGet
packages that `vela init` references for you.

> [!NOTE]
> Vela is in public preview (pre-1.0): a minor version (`0.y`) may contain breaking changes, with the migration in the
> [changelog](https://github.com/allandecastro/vela/blob/main/CHANGELOG.md). Pin the versions in your project and read the changelog before you update.

## Prerequisites

- **.NET 10 SDK.** The CLI is a `net10.0` tool. The same SDK builds the `net48` plugin projects on any OS, because
  it brings the .NET Framework reference assemblies, and runs the `net10.0` test projects that `vela init` scaffolds
  with `dotnet test` on Windows, macOS and Linux. A test project created by an earlier `vela init` targets `net48`:
  see [Testing](../guides/testing.md#target-framework) to run it outside Windows or move it to `net10.0`.
- **A Dataverse solution and its publisher.** `vela plan` and `vela apply --solution <uniqueName>` deploy into an
  existing unmanaged solution and take the plugin package's required publisher prefix from it. Create the solution
  first (see [Create a solution](https://learn.microsoft.com/power-apps/maker/data-platform/create-solution) on
  Microsoft Learn). `vela solution show <uniqueName>` prints its prefix.

## Install from nuget.org

```bash
dotnet tool install --global Vela.Cli
```

To add the libraries to an existing plugin project and its test project instead of scaffolding a new solution:

```bash
dotnet add package Vela.Plugins
dotnet add package Vela.Testing
```

Behind a corporate proxy, see [Behind a proxy](../guides/cli-overview.md#behind-a-proxy): `vela` reads
`HTTPS_PROXY` and `NO_PROXY` (or the system settings), not a `.config` file.

## Install from a locally built package (contributors)

```bash
dotnet pack ./src/Vela.Cli -c Release -o ./artifacts/cli
dotnet tool install --global --add-source ./artifacts/cli Vela.Cli
```

## Verify and update

```bash
vela version
```

`vela update` updates the tool to the latest version (`--version <x.y.z>` installs a given one). It runs
`dotnet tool update --global Vela.Cli`, which you can also run yourself. On Windows, run it from a new shell if the
update fails because the running executable is locked.

## Next steps

- **[Quickstart](quickstart.md)**: from an empty folder to a tested, registered plugin in five steps.
- **[The vela CLI](../guides/cli-overview.md)**: commands, exit codes and secret handling, with the
  [CLI cheat sheet](../reference/cli-cheatsheet.md).
