# Vela

**Build Dataverse with confidence.** Vela is a framework, a CLI and a test harness for Microsoft Dataverse plugins
and Custom APIs, with a preview-first `plan` → `apply` workflow.

Vela is pre-1.0: until 1.0, a minor version (`0.y`) may contain breaking changes, which the changelog calls out.

| Package | What it is |
| --- | --- |
| `Vela.Plugins` | The plugin runtime (.NET Framework 4.6.2; a .NET 10.0 build for tests, never deployed): fluent step and Custom API registration, typed handler contexts, DI, caching. Bundles the Roslyn analyzers (VELA001-VELA028, several with a code fix) and the source generator for typed images and step contexts. |
| `Vela.Messages` | Typed request/response base classes (`TypedRequest`, `CustomApiRequest`, ...), a dependency of `Vela.Plugins` that client code can use alone. |
| `Vela.Testing` | The no-connection test harness: an in-memory Dataverse and plugin pipeline, and a fake execution context for single-plugin edge cases. |
| `Vela.Cli` | The `vela` .NET tool: `plan` / `apply` registrations, `init` / `add` scaffolding, `models` generation, `sign`. |

## Install

```bash
dotnet add package Vela.Plugins                 # in your plugin project
dotnet add package Vela.Testing                 # in its test project
dotnet tool install --global Vela.Cli           # the vela command
```

## Example

```csharp
namespace Zava.Plugins.Account.Plugins
{
    using Vela.Context;
    using Vela.Plugin;
    using Zava.Shared.Models.Generated;   // the early-bound Account

    public sealed partial class AccountPostUpdate(string unsecureConfig, string secureConfig)
        : EntityPluginBase<Account>(unsecureConfig, secureConfig)
    {
        protected override void RegisterPluginSteps() =>
            RegisterStep().OnUpdate().PostOperation().Sync()
                .FilterOn(a => a.Name)
                .Handle(OnUpdated);

        private void OnUpdated(IUpdatePostContext<Account> ctx) =>
            ctx.Trace("Account renamed to '{0}'", ctx.Request.Target.Name);
    }
}
```

Build the plugin package, then preview and apply it into your solution (`--solution` is required: it names the
existing solution the components are added to, and gives a package without a publisher prefix the solution's, which
Dataverse requires; `apply` asks for confirmation on a terminal):

```bash
vela plan  --packages-dir artifacts --solution ZavaSales --interactive
vela apply --packages-dir artifacts --solution ZavaSales --interactive
```

## Documentation

Guides and reference: **https://allandecastro.github.io/vela/** · Source and changelog:
https://github.com/allandecastro/vela
