using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Vela.Cli.Tests.TestSupport;
using Xunit;
using static Vela.Cli.CliExitCodes;

namespace Vela.Cli.Tests;

// vela env show (vela#781): the facts about an environment, in the shapes read live on dev environments.
public class EnvInventoryReaderTests
{
    private static readonly Guid Currency = Guid.NewGuid();
    private static readonly Guid SalesHubUnique = Guid.NewGuid();
    private static readonly Guid SalesHubSiteMap = Guid.NewGuid();
    private static readonly Guid OutlookUnique = Guid.NewGuid();
    private static readonly Guid OtherAppsSiteMap = Guid.NewGuid();

    private const string SalesSiteMap = """
        <SiteMap IntroducedVersion="7.0.0.0">
          <Area Id="Sales">
            <Group Id="Customers">
              <SubArea Id="nav_accts" Entity="account" />
              <SubArea Id="nav_conts" Entity="Contact" />
              <SubArea Id="dashboards" Url="/workplace/home_dashboards.aspx" />
              <SubArea Id="slas" Url="/main.aspx?pagetype=entitylist&amp;ETN=SLA&amp;viewid=1" />
            </Group>
            <Group Id="Sales">
              <SubArea Id="nav_opps" Entity="opportunity" />
              <SubArea Id="nav_accts_again" Entity="account" />
            </Group>
          </Area>
        </SiteMap>
        """;

    internal static FakeOrgService Org() => new()
    {
        OnRetrieveMultiple = q => q.EntityName switch
        {
            "organization" => FakeOrgService.Collection(new Entity("organization", Guid.NewGuid())
            {
                ["name"] = "zava-dev",
                ["languagecode"] = 1033,
                ["basecurrencyid"] = new EntityReference("transactioncurrency", Currency) { Name = "Euro" },
            }),
            "solution" => FakeOrgService.Collection(
                Solution("msdyn_OmnichannelSMSPatch", "Omnichannel - SMS Patch", "1.5.29.30", managed: true, "Dynamics 365", "msdyn", patchOf: "Omnichannel – SMS"),
                Solution("ZavaSales", "Zava Sales", "1.0.0.0", managed: false, "Zava", "zava"),
                Solution("Orphan", "No publisher", "1.0", managed: false, null, null)),
            "package" => FakeOrgService.Collection(
                Package("msdynce_SalesAnchor", "msdynce_Sales", "9.0.26122.10006"),
                Package("msdynce_ServiceAnchor", "msdynce_Service", "9.0.26121.1006")),
            "languagelocale" => FakeOrgService.Collection(
                new Entity("languagelocale", Guid.NewGuid()) { ["localeid"] = 1033, ["code"] = "en-us", ["name"] = "English - United States" },
                new Entity("languagelocale", Guid.NewGuid()) { ["localeid"] = 1036, ["code"] = "fr-fr", ["name"] = "French - France" }),
            "appmodule" => FakeOrgService.Collection(
                App("msdynce_saleshub", "Sales Hub", managed: true, state: 0, SalesHubUnique),
                App("zava_Sales", "Zava Sales", managed: false, state: 1, Guid.NewGuid()),
                App("AppforOutlookModule", "App for Outlook", managed: true, state: 0, OutlookUnique)),
            "appmodulecomponent" => FakeOrgService.Collection(
                Component(SalesHubUnique, SalesHubSiteMap),
                Component(OutlookUnique, OtherAppsSiteMap),
                Component(Guid.NewGuid(), Guid.NewGuid())), // an app this identity cannot read
            _ => new EntityCollection(),
        },
        OnRetrieve = (entity, id, _) => entity switch
        {
            "transactioncurrency" => new Entity(entity, id) { ["isocurrencycode"] = "EUR", ["currencyname"] = "Euro" },
            "sitemap" when id == SalesHubSiteMap => new Entity(entity, id) { ["sitemapxml"] = SalesSiteMap },
            "sitemap" => new Entity(entity, id) { ["sitemapxml"] = "<SiteMap><Area><Group><SubArea Url=\"/x\" /></Group></Area></SiteMap>" },
            _ => throw new InvalidOperationException($"unexpected Retrieve of {entity}"),
        },
        OnExecute = request => request switch
        {
            RetrieveVersionRequest => new RetrieveVersionResponse { Results = { ["Version"] = "9.2.26122.131" } },
            RetrieveProvisionedLanguagesRequest => new RetrieveProvisionedLanguagesResponse { Results = { ["RetrieveProvisionedLanguages"] = new[] { 1036, 1033 } } },
            _ => null,
        },
    };

    [Fact]
    public void Organization_reads_the_version_languages_and_base_currency()
    {
        EnvOrganization org = EnvInventoryReader.Organization(Org());

        Assert.Equal(("zava-dev", "9.2.26122.131"), (org.Name, org.Version));
        Assert.Equal(new EnvLanguage(1033, "en-us", "English - United States"), org.BaseLanguage);
        Assert.Equal(new[] { "1033:en-us", "1036:fr-fr" }, org.Languages.Select(l => $"{l.Lcid}:{l.Code}"));
        Assert.Equal(new EnvCurrency("EUR", "Euro"), org.BaseCurrency);
    }

    // The base language is listed among the languages even when the provisioned list leaves it out.
    [Fact]
    public void The_base_language_is_always_among_the_languages()
    {
        FakeOrgService service = Org();
        Func<OrganizationRequest, OrganizationResponse?> inner = service.OnExecute!;
        service.OnExecute = r => r is RetrieveProvisionedLanguagesRequest
            ? new RetrieveProvisionedLanguagesResponse { Results = { ["RetrieveProvisionedLanguages"] = new[] { 1036 } } }
            : inner(r);

        Assert.Equal(new[] { 1033, 1036 }, EnvInventoryReader.Organization(service).Languages.Select(l => l.Lcid));
    }

    // Review of #808: the names come from the environment's languagelocale table, not from the host's cultures (empty
    // under invariant globalization); a language the table does not hold keeps its LCID alone.
    [Fact]
    public void Languages_are_named_from_the_environment()
    {
        FakeOrgService service = Org();
        Func<OrganizationRequest, OrganizationResponse?> inner = service.OnExecute!;
        service.OnExecute = r => r is RetrieveProvisionedLanguagesRequest
            ? new RetrieveProvisionedLanguagesResponse { Results = { ["RetrieveProvisionedLanguages"] = new[] { 1036, 3082 } } }
            : inner(r);

        EnvOrganization org = EnvInventoryReader.Organization(service);

        Assert.Equal(new[]
        {
            new EnvLanguage(1033, "en-us", "English - United States"),
            new EnvLanguage(1036, "fr-fr", "French - France"),
            new EnvLanguage(3082, null, null),
        }, org.Languages);
        QueryExpression query = service.Queries.Single(q => q.EntityName == "languagelocale");
        Assert.Equal(new object[] { 1033, 1036, 3082 }, query.Criteria.Conditions.Single(c => c.AttributeName == "localeid").Values);
    }

    [Fact]
    public void An_organization_without_a_base_currency_has_none()
    {
        FakeOrgService service = Org();
        Func<QueryExpression, EntityCollection> inner = service.OnRetrieveMultiple;
        service.OnRetrieveMultiple = q => q.EntityName == "organization"
            ? FakeOrgService.Collection(new Entity("organization", Guid.NewGuid()) { ["name"] = "zava-dev", ["languagecode"] = 1033 })
            : inner(q);

        Assert.Null(EnvInventoryReader.Organization(service).BaseCurrency);
    }

    // Review of #808: the first-party apps are installed packages; their solutions are hidden (msdynce_Sales is not
    // visible, seen live), so the visible solutions alone did not show Dynamics 365 Sales or Customer Service.
    [Fact]
    public void Packages_list_the_installed_first_party_apps()
    {
        FakeOrgService service = Org();

        EnvPackage[] packages = EnvInventoryReader.Packages(service);

        Assert.Equal(new[] { "msdynce_Sales 9.0.26122.10006 msdynce_SalesAnchor", "msdynce_Service 9.0.26121.1006 msdynce_ServiceAnchor" }, packages.Select(p => $"{p.Application} {p.Version} {p.UniqueName}"));
        Assert.Equal("Microsoft Dynamics 365", packages[0].Publisher);
        Assert.Equal(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), packages[0].InstalledOn);
        Assert.Equal("package", Assert.Single(service.Queries).EntityName);
    }

    [Fact]
    public void Solutions_lists_the_visible_ones_unmanaged_first_with_their_publisher()
    {
        FakeOrgService service = Org();

        EnvSolution[] solutions = EnvInventoryReader.Solutions(service);

        Assert.Equal(new[]
        {
            new EnvSolution("Orphan", "No publisher", "1.0", false, null, null, null),
            new EnvSolution("ZavaSales", "Zava Sales", "1.0.0.0", false, "Zava", "zava", null),
            new EnvSolution("msdyn_OmnichannelSMSPatch", "Omnichannel - SMS Patch", "1.5.29.30", true, "Dynamics 365", "msdyn", "Omnichannel – SMS"),
        }, solutions);
        QueryExpression query = Assert.Single(service.Queries);
        Assert.Contains(query.Criteria.Conditions, c => c.AttributeName == "isvisible" && (bool)c.Values.Single());
        LinkEntity publisher = query.LinkEntities.Single();
        Assert.Equal(("publisher", "pub", JoinOperator.LeftOuter), (publisher.LinkToEntityName, publisher.EntityAlias, publisher.JoinOperator));
    }

    [Fact]
    public void Apps_list_the_tables_of_their_site_map()
    {
        FakeOrgService service = Org();

        EnvApp[] apps = EnvInventoryReader.Apps(service);

        // zava_Sales has no site map component (null), the Outlook app's site map opens no table (empty); sla comes from
        // a Url sub-area's etn (review of #808).
        Assert.Equal(new[]
        {
            "zava_Sales:False:False:null",
            "AppforOutlookModule:True:True:",
            "msdynce_saleshub:True:True:account,contact,opportunity,sla",
        }, apps.Select(a => $"{a.UniqueName}:{a.Managed}:{a.Enabled}:{(a.Tables is null ? "null" : string.Join(",", a.Tables))}"));
        QueryExpression components = service.Queries.Single(q => q.EntityName == "appmodulecomponent");
        Assert.Equal(62, components.Criteria.Conditions.Single(c => c.AttributeName == "componenttype").Values.Single());
        // Review of #808: site maps are read one by one (Retrieve), never through RetrieveMultiple, which returned a
        // shorter XML live.
        Assert.DoesNotContain(service.Queries, q => q.EntityName == "sitemap");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("<SiteMap><Area>")]
    [InlineData("<SiteMap><SubArea Url=\"/main.aspx?pagetype=dashboard\" /><SubArea Url=\"no-query\" /><SubArea Url=\"/x?etn=\" /></SiteMap>")]
    public void A_site_map_that_cannot_be_read_gives_no_table(string? xml)
    {
        Assert.Empty(EnvInventoryReader.SiteMapTables(xml));
    }

    private static Entity Package(string unique, string application, string version) => new("package", Guid.NewGuid())
    {
        ["packageuniquename"] = unique,
        ["applicationname"] = application,
        ["packageversion"] = version,
        ["publishername"] = "Microsoft Dynamics 365",
        ["installedon"] = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
    };

    private static Entity Solution(string unique, string name, string version, bool managed, string? publisher, string? prefix, string? patchOf = null)
    {
        Entity row = new("solution", Guid.NewGuid()) { ["uniquename"] = unique, ["friendlyname"] = name, ["version"] = version, ["ismanaged"] = managed };
        if (patchOf is not null)
        {
            row["parentsolutionid"] = new EntityReference("solution", Guid.NewGuid()) { Name = patchOf };
        }

        if (publisher is not null)
        {
            row["pub.friendlyname"] = new AliasedValue("publisher", "friendlyname", publisher);
            row["pub.customizationprefix"] = new AliasedValue("publisher", "customizationprefix", prefix);
        }

        return row;
    }

    private static Entity App(string unique, string name, bool managed, int state, Guid appUnique) => new("appmodule", Guid.NewGuid())
    {
        ["uniquename"] = unique,
        ["name"] = name,
        ["ismanaged"] = managed,
        ["statecode"] = new OptionSetValue(state),
        ["appmoduleidunique"] = appUnique,
    };

    private static Entity Component(Guid appUnique, Guid siteMap) => new("appmodulecomponent", Guid.NewGuid())
    {
        ["appmoduleidunique"] = new EntityReference("appmodule", appUnique),
        ["objectid"] = siteMap,
    };
}

[Collection("ConsoleRedirect")]
public class EnvCommandTests
{
    [Fact]
    public void Show_prints_the_facts_and_writes_the_json_document()
    {
        (int exit, string stdout, _) = Run(["show", "--connection-string", Connection, "--json"]);

        Assert.Equal(ExitSuccess, exit);
        using JsonDocument json = JsonDocument.Parse(stdout);
        Assert.Equal(1, json.RootElement.GetProperty("schemaVersion").GetInt32());
        JsonElement org = json.RootElement.GetProperty("organization");
        Assert.Equal("9.2.26122.131", org.GetProperty("version").GetString());
        Assert.Equal("en-us", org.GetProperty("baseLanguage").GetProperty("code").GetString());
        Assert.Equal("msdynce_Sales", json.RootElement.GetProperty("packages")[0].GetProperty("application").GetString());
        Assert.Equal("EUR", org.GetProperty("baseCurrency").GetProperty("isoCode").GetString());
        Assert.Equal(3, json.RootElement.GetProperty("solutions").GetArrayLength());
        Assert.Equal("opportunity", json.RootElement.GetProperty("apps")[2].GetProperty("tables")[2].GetString());
        Assert.True(!json.RootElement.GetProperty("apps")[0].TryGetProperty("tables", out JsonElement none) || none.ValueKind == JsonValueKind.Null); // no site map

        (exit, stdout, _) = Run(["show", "--connection-string", Connection]);
        Assert.Equal(ExitSuccess, exit);
        Assert.Contains("Environment zava-dev", stdout);
        Assert.Contains("  version: 9.2.26122.131", stdout);
        Assert.Contains("  languages: en-us (1033), fr-fr (1036)", stdout);
        Assert.Contains("Installed packages (2):", stdout);
        Assert.Contains("  msdynce_Sales 9.0.26122.10006 (msdynce_SalesAnchor)", stdout);
        Assert.Contains("(managed, Dynamics 365 (msdyn), patch of Omnichannel – SMS): Omnichannel - SMS Patch", stdout);
        Assert.Contains("  base currency: EUR (Euro)", stdout);
        Assert.Contains("Solutions (3: 2 unmanaged, 1 managed):", stdout);
        Assert.Contains("  ZavaSales 1.0.0.0 (unmanaged, Zava (zava)): Zava Sales", stdout);
        Assert.Contains("  Orphan 1.0 (unmanaged): No publisher", stdout);
        Assert.Contains("  zava_Sales (unmanaged, inactive): Zava Sales", stdout);
        Assert.Contains("    tables: account, contact, opportunity, sla", stdout);
        Assert.Contains("    tables: (none in its site map)", stdout);
        Assert.Contains("    tables: (no site map found)", stdout);
    }

    [Fact]
    public void Out_writes_the_document_and_nothing_on_stdout()
    {
        string file = Path.Combine(Path.GetTempPath(), "vela-env-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            (int exit, string stdout, _) = Run(["show", "--connection-string", Connection, "--out", file]);

            Assert.Equal(ExitSuccess, exit);
            Assert.Equal(string.Empty, stdout);
            using JsonDocument json = JsonDocument.Parse(File.ReadAllText(file));
            Assert.Equal("zava-dev", json.RootElement.GetProperty("organization").GetProperty("name").GetString());
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Theory]
    [InlineData(new[] { "list" }, "Usage: vela env show")]
    [InlineData(new[] { "show", "account", "--connection-string", Connection }, "takes no argument: 'account'")]
    [InlineData(new[] { "show", "--package", "a.nupkg" }, "--package")]
    public void Invalid_arguments_exit_2(string[] args, string message)
    {
        (int exit, _, string stderr) = Run(args);

        Assert.Equal(ExitInvalidArguments, exit);
        Assert.Contains(message, stderr);
    }

    [Fact]
    public void A_failed_read_exits_4()
    {
        (int exit, _, string stderr) = Run(["show", "--connection-string", Connection], new FakeOrgService());

        Assert.Equal(ExitError, exit);
        Assert.Contains("Could not read the environment", stderr);
    }

    // A connection string, so no credential is acquired (CI has no Azure login): the read is replaced anyway.
    private const string Connection = "AuthType=ClientSecret;Url=https://x.crm.dynamics.com;ClientId=00000000-0000-0000-0000-000000000001;ClientSecret=s";

    private static (int Exit, string Stdout, string Stderr) Run(string[] args, FakeOrgService? service = null)
    {
        var original = EnvCommand.ReadWith;
        TextWriter outWriter = Console.Out, errWriter = Console.Error;
        StringWriter stdout = new(), stderr = new();
        try
        {
            EnvCommand.ReadWith = (_, read) => read(service ?? EnvInventoryReaderTests.Org());
            Console.SetOut(stdout);
            Console.SetError(stderr);
            int exit = EnvCommand.Run(args, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            return (exit, stdout.ToString(), stderr.ToString());
        }
        finally
        {
            EnvCommand.ReadWith = original;
            Console.SetOut(outWriter);
            Console.SetError(errWriter);
        }
    }
}
