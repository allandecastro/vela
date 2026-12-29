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
                Solution("msdynce_Sales", "Dynamics 365 Sales", "9.0.2.1", managed: true, "Dynamics 365", "msdyn"),
                Solution("ZavaSales", "Zava Sales", "1.0.0.0", managed: false, "Zava", "zava"),
                Solution("Orphan", "No publisher", "1.0", managed: false, null, null)),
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
        Assert.Equal(new EnvLanguage(1033, "en-US"), org.BaseLanguage);
        Assert.Equal(new[] { "1033:en-US", "1036:fr-FR" }, org.Languages.Select(l => $"{l.Lcid}:{l.Name}"));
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

    [Theory]
    [InlineData(1036, "fr-FR")]
    [InlineData(3082, "es-ES")]
    [InlineData(999999, null)]
    public void A_language_is_named_after_its_culture_when_dotnet_knows_it(int lcid, string? name)
    {
        Assert.Equal(new EnvLanguage(lcid, name), EnvInventoryReader.Language(lcid));
    }

    [Fact]
    public void Solutions_lists_the_visible_ones_unmanaged_first_with_their_publisher()
    {
        FakeOrgService service = Org();

        EnvSolution[] solutions = EnvInventoryReader.Solutions(service);

        Assert.Equal(new[]
        {
            new EnvSolution("Orphan", "No publisher", "1.0", false, null, null),
            new EnvSolution("ZavaSales", "Zava Sales", "1.0.0.0", false, "Zava", "zava"),
            new EnvSolution("msdynce_Sales", "Dynamics 365 Sales", "9.0.2.1", true, "Dynamics 365", "msdyn"),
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

        Assert.Equal(new[]
        {
            "zava_Sales:False:False:",
            "AppforOutlookModule:True:True:",
            "msdynce_saleshub:True:True:account,contact,opportunity",
        }, apps.Select(a => $"{a.UniqueName}:{a.Managed}:{a.Enabled}:{string.Join(",", a.Tables)}"));
        QueryExpression components = service.Queries.Single(q => q.EntityName == "appmodulecomponent");
        Assert.Equal(62, components.Criteria.Conditions.Single(c => c.AttributeName == "componenttype").Values.Single());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("<SiteMap><Area>")]
    public void A_site_map_that_cannot_be_read_gives_no_table(string? xml)
    {
        Assert.Empty(EnvInventoryReader.SiteMapTables(xml));
    }

    private static Entity Solution(string unique, string name, string version, bool managed, string? publisher, string? prefix)
    {
        Entity row = new("solution", Guid.NewGuid()) { ["uniquename"] = unique, ["friendlyname"] = name, ["version"] = version, ["ismanaged"] = managed };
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
        Assert.Equal("en-US", org.GetProperty("baseLanguage").GetProperty("name").GetString());
        Assert.Equal("EUR", org.GetProperty("baseCurrency").GetProperty("isoCode").GetString());
        Assert.Equal(3, json.RootElement.GetProperty("solutions").GetArrayLength());
        Assert.Equal("opportunity", json.RootElement.GetProperty("apps")[2].GetProperty("tables")[2].GetString());

        (exit, stdout, _) = Run(["show", "--connection-string", Connection]);
        Assert.Equal(ExitSuccess, exit);
        Assert.Contains("Environment zava-dev", stdout);
        Assert.Contains("  version: 9.2.26122.131", stdout);
        Assert.Contains("  languages: en-US (1033), fr-FR (1036)", stdout);
        Assert.Contains("  base currency: EUR (Euro)", stdout);
        Assert.Contains("Solutions (3: 2 unmanaged, 1 managed):", stdout);
        Assert.Contains("  ZavaSales 1.0.0.0 (unmanaged, Zava (zava)): Zava Sales", stdout);
        Assert.Contains("  Orphan 1.0 (unmanaged): No publisher", stdout);
        Assert.Contains("  zava_Sales (unmanaged, inactive): Zava Sales", stdout);
        Assert.Contains("    tables: account, contact, opportunity", stdout);
        Assert.Contains("    tables: (none in its site map)", stdout);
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
