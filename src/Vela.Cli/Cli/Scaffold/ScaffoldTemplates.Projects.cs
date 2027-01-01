namespace Vela.Cli;

/// <summary>Project-file (.csproj) templates for the generated solution.</summary>
internal static partial class ScaffoldTemplates
{
    // ---- Shared project ---------------------------------------------------

    public static string SharedCsproj(ScaffoldOptions options) =>
$$"""
<Project Sdk="Microsoft.NET.Sdk">

  <PropertyGroup>
    <!-- net48 is consumed by the plugin projects; net10.0 by the ConsoleApp. -->
    <TargetFrameworks>net48;net10.0</TargetFrameworks>
    <RootNamespace>{{options.Prefix}}.Shared</RootNamespace>
    <AssemblyName>{{options.Prefix}}.Shared</AssemblyName>
    <!-- Emit the XML documentation file so the model and service docs show in IntelliSense in the plugin projects.
         CS1591 (missing XML comment) is silenced in this project only: the early-bound models, messages and roles
         that `vela models` writes here do not document every member (constructors, constants, choice values). -->
    <GenerateDocumentationFile>true</GenerateDocumentationFile>
    <NoWarn>$(NoWarn);CS1591</NoWarn>
  </PropertyGroup>

  <!-- net48: the plugin sandbox provides the SDK, so these reference assemblies are PrivateAssets. -->
  <ItemGroup Condition="'$(TargetFramework)' == 'net48'">
    <PackageReference Include="Microsoft.CrmSdk.CoreAssemblies" Version="{{CrmCoreAssembliesVersion}}" PrivateAssets="all" />
    <!-- `vela models` emits [StringLength]/[Range] DataAnnotations by default; on net48 those types live in the
         System.ComponentModel.DataAnnotations framework assembly, which is not referenced by default. -->
    <Reference Include="System.ComponentModel.DataAnnotations" />
    <!-- Pin the patched System.Security.Cryptography.Xml (a transitive SDK dependency ships an advisory version,
         NU1903). PrivateAssets so it stays compile-only and is not deployed to the plugin sandbox, which
         provides its own. -->
    <PackageReference Include="System.Security.Cryptography.Xml" Version="{{CryptographyXmlVersion}}" PrivateAssets="all" />
  </ItemGroup>

  <!-- net10.0: the cross-platform client supplies Microsoft.Xrm.Sdk for the ConsoleApp. -->
  <ItemGroup Condition="'$(TargetFramework)' == 'net10.0'">
    <PackageReference Include="Microsoft.PowerPlatform.Dataverse.Client" Version="{{DataverseClientVersion}}" />
    <!-- Pin the patched System.Security.Cryptography.Xml and .Pkcs over the client's advisory transitive versions
         (NU1902/NU1903). -->
    <PackageReference Include="System.Security.Cryptography.Xml" Version="{{CryptographyXmlVersion}}" />
    <PackageReference Include="System.Security.Cryptography.Pkcs" Version="{{CryptographyPkcsVersion}}" />
  </ItemGroup>

  <!-- The On<Message>() step extensions `vela models` writes to Messages/*.Steps.cs need Vela.Plugins: the plugin
       projects compile them, not this one. -->
  <ItemGroup>
    <Compile Remove="Models\Generated\Messages\*.Steps.cs" />
  </ItemGroup>

  <!-- Vela.Messages holds the SDK-only TypedRequest/TypedResponse base types and the message source types
       (IMessageSource, DictionaryMessageSource), and multi-targets net462;net10.0, so generated Custom API
       request/response contracts and the project's message texts compile here and can be used from anywhere
       (plugins on net48, the ConsoleApp / integrations on net10.0). -->
  <ItemGroup>
    <PackageReference Include="Vela.Messages" Version="{{options.CoreVersion}}" />
  </ItemGroup>

</Project>
""";

    // ---- Plugin / Integration project file -------------------------------

    public static string PluginCsproj(string projectName, string sharedProjectName, string coreVersion, bool withSigningTarget = false, string? packageId = null)
    {
        string signingTarget = withSigningTarget ? SigningBuildTarget() : string.Empty;
        return
$$"""
<Project Sdk="Microsoft.NET.Sdk">

  <PropertyGroup>
    <!-- .NET Framework 4.8 is the version Microsoft supports and recommends for plug-ins (4.8.1 is not supported). -->
    <TargetFramework>net48</TargetFramework>
    <RootNamespace>{{projectName}}</RootNamespace>
    <AssemblyName>{{projectName}}</AssemblyName>
    <PackageId>{{packageId ?? projectName}}</PackageId>
    <!-- The package version stays fixed: Dataverse keeps the version a plugin package was created with and cannot
         change it afterwards, and a fixed version keeps the package path in artifacts/ stable for vela plan/apply. -->
    <Version>1.0.0</Version>
    <!-- Vela.Plugins' build targets give this project an auto-incremented assembly version (1.0.*) and repack the
         package on every build; set VelaPluginPackageDefaults to false to turn them off. -->
    <!-- Emit the XML documentation file and check the comments: a public type or member without a <summary> is a
         CS1591 warning (kept a warning, not an error). -->
    <GenerateDocumentationFile>true</GenerateDocumentationFile>
    <!-- The Power Platform plugin SDK bundles the assembly plus its dependent assemblies into a plugin-package
         .nupkg. That bundling runs on BUILD (it packs the publish output), so `dotnet build -c Release` produces
         the deployable package, NOT `dotnet pack` (run cold it skips the publish and emits an assembly-less
         package that vela plan rejects with "No assemblies found"). PackageOutputPath drops the package into the
         solution's artifacts folder so vela plan can read it from there. -->
    <GeneratePackageOnBuild>true</GeneratePackageOnBuild>
    <PackageOutputPath>$(MSBuildProjectDirectory)\..\..\artifacts</PackageOutputPath>
    <IsWorkflowActivity>false</IsWorkflowActivity>
  </PropertyGroup>

  <ItemGroup>
    <PackageReference Include="Microsoft.CrmSdk.CoreAssemblies" Version="{{CrmCoreAssembliesVersion}}" PrivateAssets="all" />
    <PackageReference Include="Microsoft.PowerApps.MSBuild.Plugin" Version="{{PluginSdkVersion}}" PrivateAssets="all" />
    <PackageReference Include="Vela.Plugins" Version="{{coreVersion}}" />
    <!-- HttpClient on .NET Framework binds against this GAC facade; without it, outbound HTTP (e.g. a managed-identity
         call) fails to compile/load. Harmless when unused. -->
    <Reference Include="System.Net.Http" />
  </ItemGroup>

  <ItemGroup>
    <ProjectReference Include="..\{{sharedProjectName}}\{{sharedProjectName}}.csproj" />
  </ItemGroup>

  <!-- `vela models` (messages and Custom APIs) writes each message's On<Message>() step extension to
       Messages/*.Steps.cs beside its contract. They extend the Vela.Plugins step builder, which the Shared project
       does not reference, so the plugin project compiles them. -->
  <ItemGroup>
    <Compile Include="..\{{sharedProjectName}}\Models\Generated\Messages\*.Steps.cs" Link="Models\Generated\Messages\%(Filename)%(Extension)" />
  </ItemGroup>

  <!-- Register this assembly's early-bound entity types with the SDK serializer. Without it, passing an
       early-bound entity (e.g. new Account { ... }) to ctx.Service.Create/Update inside a plugin fails at
       runtime with a SerializationException ("The deserializer has no knowledge of any type that maps to the
       name '<namespace>:Account'"), because the sandbox cannot resolve the generated subclass. -->
  <ItemGroup>
    <AssemblyAttribute Include="Microsoft.Xrm.Sdk.Client.ProxyTypesAssemblyAttribute" />
  </ItemGroup>
{{signingTarget}}
</Project>
""";
    }

    // Opt-in MSBuild target that NuGet-signs the packed plugin package on a developer machine by shelling
    // out to `vela sign`. Inert until a certificate source is configured, and suppressed inside CI (each CI
    // system sets its own variable) so the pipeline owns its own signing step - no double-signing.
    private static string SigningBuildTarget() =>
$$"""

  <!--
    Opt-in local package signing (a trusted signature is needed when the plugin uses a managed identity).
    Configure ONE certificate source and `dotnet build -c Release` signs automatically (this target runs
    AfterTargets="Pack", which fires during the build via GeneratePackageOnBuild); inert otherwise, and skipped
    inside CI (GITHUB_ACTIONS / TF_BUILD), which should own their own signing step.
    Requires the `vela` CLI on PATH: dotnet tool install -g Vela.Cli

      PluginSigningFingerprint : SHA-256 fingerprint of a cert in CurrentUser\My (recommended; no secret on disk)
      PluginSigningCertificate : path to a .pfx file, plus ONE of -
        PluginSigningCredential : a Windows Credential Manager entry holding the password (preferred)
        PluginSigningPassword   : the password directly (avoid persisting it)
  -->
  <Target Name="SignPluginPackage" AfterTargets="Pack"
          Condition=" ('$(PluginSigningFingerprint)' != '' or '$(PluginSigningCertificate)' != '') and '$(GITHUB_ACTIONS)' != 'true' and '$(TF_BUILD)' != 'True' ">
    <!-- EnsureTrailingSlash keeps the path correct whether or not PackageOutputPath already ends in a separator (e.g. `pack -o artifacts`). -->
    <PropertyGroup>
      <_SignPackage>$([MSBuild]::EnsureTrailingSlash('$(PackageOutputPath)'))$(PackageId).$(PackageVersion).nupkg</_SignPackage>
    </PropertyGroup>
    <!-- 1) Certificate store, by fingerprint (takes precedence). -->
    <Exec Condition=" '$(PluginSigningFingerprint)' != '' "
          Command="vela sign --package &quot;$(_SignPackage)&quot; --fingerprint &quot;$(PluginSigningFingerprint)&quot;" />
    <!-- 2) .pfx file + password from Windows Credential Manager. -->
    <Exec Condition=" '$(PluginSigningFingerprint)' == '' and '$(PluginSigningCertificate)' != '' and '$(PluginSigningCredential)' != '' "
          Command="vela sign --package &quot;$(_SignPackage)&quot; --pfx &quot;$(PluginSigningCertificate)&quot; --pfx-credential &quot;$(PluginSigningCredential)&quot;" />
    <!-- 3) .pfx file + password passed directly. The password reaches vela through an environment variable, never
         its command line (which other users can read on a shared host); Escape keeps a ';' in it intact. -->
    <Exec Condition=" '$(PluginSigningFingerprint)' == '' and '$(PluginSigningCertificate)' != '' and '$(PluginSigningCredential)' == '' "
          EnvironmentVariables="VELA_SIGN_PFX_PASSWORD=$([MSBuild]::Escape('$(PluginSigningPassword)'))"
          Command="vela sign --package &quot;$(_SignPackage)&quot; --pfx &quot;$(PluginSigningCertificate)&quot; --pfx-password-env VELA_SIGN_PFX_PASSWORD" />
  </Target>
""";

    // ---- Plugin project: assembly-wide files ------------------------------

    // The assembly's IServiceRegistrar (docs/guides/dependency-injection.md, docs/guides/localization.md). Generated
    // empty in every plugin project, minimal or --samples: the attribute may appear once per assembly, so the samples
    // never declare their own. The message source line stays commented until the Shared project holds message texts.
    public static string ProjectServicesFile(string ns) =>
$$"""
[assembly: Vela.DI.VelaServiceRegistrar(typeof({{ns}}.ProjectServices))]

namespace {{ns}}
{
    using Vela.Context;
    using Vela.DI;

    /// <summary>
    /// The services shared by the whole assembly. The services and message sources registered here apply to every
    /// plugin and Custom API of this assembly, before each one's own <c>ConfigureServices</c> (which can still
    /// override them). Keep it stateless: the sandbox shares one instance across executions.
    /// </summary>
    public sealed class ProjectServices : IServiceRegistrar
    {
        /// <inheritdoc />
        public void Register(SimpleServiceResolver services, ILocalPluginContext context)
        {
            // The project's message texts, once the Shared project holds them (see the localization guide), with
            // `using Vela.Localization;` and the Shared namespace that declares ProjectMessages:
            // context.GetRequiredService<IMessageService>().AddSource(ProjectMessages.Source);

            // A service every plugin of the assembly resolves with ctx.GetRequiredService<IMyService>():
            // services.AddScoped<IMyService>(_ => new MyService(context.Service));
        }
    }
}
""";

    // ---- Tests project ----------------------------------------------------

    public static string TestsCsproj(string testProjectName, string pluginsProjectName, string sharedProjectName, string coreVersion) =>
$$"""
<Project Sdk="Microsoft.NET.Sdk">

  <PropertyGroup>
    <!-- The tests run on .NET 10, so `dotnet test` works on Windows, macOS and Linux. The plugin project stays on net48
         (what Dataverse runs) and is not referenced: its sources are compiled into this test assembly below, so the
         deployed plugin package does not change. Vela.Plugins and Vela.Testing ship a net10.0 build for this. -->
    <TargetFramework>net10.0</TargetFramework>
    <RootNamespace>{{testProjectName}}</RootNamespace>
    <AssemblyName>{{testProjectName}}</AssemblyName>
    <IsPackable>false</IsPackable>
    <!-- In a solution build, a ProjectReference that MSBuild cannot match to the solution configuration (its path
         differs in form, e.g. through a symlink) is otherwise built WITHOUT Configuration/Platform, i.e. a second,
         Debug build of the referenced project running in parallel with the solution's Release one. Inheriting this
         project's Configuration/Platform makes it the same build, run once. -->
    <ShouldUnsetParentConfigurationAndPlatform>false</ShouldUnsetParentConfigurationAndPlatform>
  </PropertyGroup>

  <ItemGroup>
    <PackageReference Include="Microsoft.NET.Test.Sdk" Version="{{TestSdkVersion}}" />
    <PackageReference Include="xunit" Version="{{XunitVersion}}" />
    <PackageReference Include="xunit.runner.visualstudio" Version="{{XunitRunnerVersion}}" />
    <!-- Vela.Testing resolves from nuget.org, the same source as Vela.Plugins. -->
    <PackageReference Include="Vela.Testing" Version="{{coreVersion}}" />
  </ItemGroup>

  <ItemGroup>
    <!-- Test projects live under tests/; the projects under test are under src/. -->
    <ProjectReference Include="..\..\src\{{sharedProjectName}}\{{sharedProjectName}}.csproj" />
  </ItemGroup>

  <!-- The code under test: the plugin project's sources, and the step extensions `vela models` writes beside the
       message contracts in the Shared project (the plugin project compiles them too). A Properties\AssemblyInfo.cs
       stays out: its assembly attributes would clash with this assembly's. A reference added to the plugin project
       (a package, an assembly, a project) is not inherited: add it here too. -->
  <ItemGroup>
    <Compile Include="..\..\src\{{pluginsProjectName}}\**\*.cs" Exclude="..\..\src\{{pluginsProjectName}}\bin\**;..\..\src\{{pluginsProjectName}}\obj\**;..\..\src\{{pluginsProjectName}}\Properties\AssemblyInfo.cs" Link="{{pluginsProjectName}}\%(RecursiveDir)%(Filename)%(Extension)" />
    <Compile Include="..\..\src\{{sharedProjectName}}\Models\Generated\Messages\*.Steps.cs" Link="{{pluginsProjectName}}\Models\Generated\Messages\%(Filename)%(Extension)" />
  </ItemGroup>

</Project>
""";

    // ---- ConsoleApp project ----------------------------------------------

    public static string ConsoleCsproj(ScaffoldOptions options) =>
$$"""
<Project Sdk="Microsoft.NET.Sdk">

  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <RootNamespace>{{options.Prefix}}.ConsoleApp</RootNamespace>
    <AssemblyName>{{options.Prefix}}.ConsoleApp</AssemblyName>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <RollForward>Major</RollForward>
  </PropertyGroup>

  <ItemGroup>
    <PackageReference Include="Microsoft.PowerPlatform.Dataverse.Client" Version="{{DataverseClientVersion}}" />
    <!-- Pin the patched System.Security.Cryptography.Xml and .Pkcs over the client's advisory transitive versions
         (NU1902/NU1903). -->
    <PackageReference Include="System.Security.Cryptography.Xml" Version="{{CryptographyXmlVersion}}" />
    <PackageReference Include="System.Security.Cryptography.Pkcs" Version="{{CryptographyPkcsVersion}}" />
  </ItemGroup>

  <ItemGroup>
    <ProjectReference Include="..\{{options.Prefix}}.Shared\{{options.Prefix}}.Shared.csproj" />
  </ItemGroup>

</Project>
""";
}
