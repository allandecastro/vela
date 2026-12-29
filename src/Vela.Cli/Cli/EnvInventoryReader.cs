using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

namespace Vela.Cli;

/// <summary>
/// <c>vela env show</c> (vela#781): the facts about an environment that only the environment knows (its version,
/// languages, base currency, the solutions installed and the model-driven apps with the tables of their site map),
/// read with the connected identity's privileges.
/// </summary>
internal static class EnvInventoryReader
{
    internal static EnvDocument Read(IOrganizationService service, string? environment) =>
        new(environment, Organization(service), Packages(service), Solutions(service), Apps(service));

    internal static EnvOrganization Organization(IOrganizationService service)
    {
        Entity organization = service.RetrieveMultiple(new QueryExpression("organization")
        {
            ColumnSet = new ColumnSet("name", "languagecode", "basecurrencyid"),
            TopCount = 1,
        }).Entities.FirstOrDefault() ?? throw new InvalidOperationException("The organization row could not be read.");

        string version = ((RetrieveVersionResponse)service.Execute(new RetrieveVersionRequest())).Version;
        int baseLanguage = organization.GetAttributeValue<int?>("languagecode") ?? 0;
        int[] provisioned = ((RetrieveProvisionedLanguagesResponse)service.Execute(new RetrieveProvisionedLanguagesRequest())).RetrieveProvisionedLanguages;

        EnvCurrency? currency = null;
        if (organization.GetAttributeValue<EntityReference>("basecurrencyid") is { } currencyRef)
        {
            Entity row = service.Retrieve("transactioncurrency", currencyRef.Id, new ColumnSet("isocurrencycode", "currencyname"));
            currency = new EnvCurrency(row.GetAttributeValue<string>("isocurrencycode") ?? string.Empty, row.GetAttributeValue<string>("currencyname") ?? currencyRef.Name ?? string.Empty);
        }

        int[] lcids = provisioned.Union([baseLanguage]).Where(l => l != 0).OrderBy(l => l).ToArray();
        Dictionary<int, EnvLanguage> languages = Languages(service, lcids);
        EnvLanguage Language(int lcid) => languages.TryGetValue(lcid, out EnvLanguage? found) ? found : new EnvLanguage(lcid, null, null);

        return new EnvOrganization(
            Name: organization.GetAttributeValue<string>("name") ?? string.Empty,
            Version: version,
            BaseLanguage: Language(baseLanguage),
            Languages: lcids.Select(Language).ToArray(),
            BaseCurrency: currency);
    }

    // The code and name of each language come from the environment's languagelocale table (en-us, English - United
    // States), not from the host's cultures, which are empty under invariant globalization.
    private static Dictionary<int, EnvLanguage> Languages(IOrganizationService service, int[] lcids)
    {
        if (lcids.Length == 0)
        {
            return new Dictionary<int, EnvLanguage>();
        }

        QueryExpression query = new("languagelocale") { ColumnSet = new ColumnSet("localeid", "code", "name") };
        query.Criteria.AddCondition("localeid", ConditionOperator.In, lcids.Cast<object>().ToArray());
        Dictionary<int, EnvLanguage> found = new();
        foreach (Entity row in service.RetrieveAll(query))
        {
            if (row.GetAttributeValue<int?>("localeid") is { } lcid)
            {
                found[lcid] = new EnvLanguage(lcid, row.GetAttributeValue<string>("code"), row.GetAttributeValue<string>("name"));
            }
        }

        return found;
    }

    /// <summary>
    /// The packages installed in the environment (the <c>package</c> table): the first-party apps such as Dynamics 365
    /// Sales or Customer Service and their parts, with their version. Their solutions are mostly not visible, so the
    /// solutions list alone does not show them (msdynce_Sales is hidden, seen live).
    /// </summary>
    internal static EnvPackage[] Packages(IOrganizationService service) =>
        service.RetrieveAll(new QueryExpression("package") { ColumnSet = new ColumnSet("applicationname", "packageuniquename", "packageversion", "publishername", "installedon") })
            .Select(row => new EnvPackage(
                UniqueName: row.GetAttributeValue<string>("packageuniquename") ?? string.Empty,
                Application: row.GetAttributeValue<string>("applicationname") ?? string.Empty,
                Version: row.GetAttributeValue<string>("packageversion") ?? string.Empty,
                Publisher: row.GetAttributeValue<string>("publishername"),
                InstalledOn: row.GetAttributeValue<DateTime?>("installedon")))
            .OrderBy(p => p.Application, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.UniqueName, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    /// <summary>The visible solutions (<c>isvisible</c>), managed or not, with their publisher; a patch names its
    /// parent solution.</summary>
    internal static EnvSolution[] Solutions(IOrganizationService service)
    {
        QueryExpression query = new("solution") { ColumnSet = new ColumnSet("uniquename", "friendlyname", "version", "ismanaged", "parentsolutionid") };
        query.Criteria.AddCondition("isvisible", ConditionOperator.Equal, true);
        LinkEntity publisher = query.AddLink("publisher", "publisherid", "publisherid", JoinOperator.LeftOuter);
        publisher.EntityAlias = "pub";
        publisher.Columns = new ColumnSet("friendlyname", "customizationprefix");

        return service.RetrieveAll(query)
            .Select(row => new EnvSolution(
                UniqueName: row.GetAttributeValue<string>("uniquename") ?? string.Empty,
                Name: row.GetAttributeValue<string>("friendlyname") ?? string.Empty,
                Version: row.GetAttributeValue<string>("version") ?? string.Empty,
                Managed: row.GetAttributeValue<bool?>("ismanaged") ?? false,
                Publisher: Aliased(row, "pub.friendlyname"),
                Prefix: Aliased(row, "pub.customizationprefix"),
                PatchOf: row.GetAttributeValue<EntityReference>("parentsolutionid")?.Name))
            .OrderBy(s => s.Managed)
            .ThenBy(s => s.UniqueName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>
    /// The model-driven apps, each with the tables its site map navigates to (the <c>Entity</c> of its sub-areas). An
    /// app is linked to its site map by an app module component of type 62 (site map).
    /// </summary>
    internal static EnvApp[] Apps(IOrganizationService service)
    {
        List<Entity> apps = service.RetrieveAll(new QueryExpression("appmodule")
        {
            ColumnSet = new ColumnSet("name", "uniquename", "ismanaged", "statecode", "appmoduleidunique"),
        });

        QueryExpression components = new("appmodulecomponent") { ColumnSet = new ColumnSet("objectid", "appmoduleidunique") };
        components.Criteria.AddCondition("componenttype", ConditionOperator.Equal, SiteMapComponentType);
        Dictionary<Guid, Guid> siteMapOfApp = new();
        foreach (Entity component in service.RetrieveAll(components))
        {
            if (component.GetAttributeValue<EntityReference>("appmoduleidunique") is { } app && component.GetAttributeValue<Guid?>("objectid") is { } siteMap)
            {
                siteMapOfApp[app.Id] = siteMap;
            }
        }

        // Each site map is read on its own: a RetrieveMultiple of the same row returned a shorter XML, without the
        // Service Management area of Customer Service Hub (18 tables instead of 42, seen live).
        Dictionary<Guid, string[]> tablesOfSiteMap = new();
        foreach (Guid siteMap in apps
            .Select(a => a.GetAttributeValue<Guid?>("appmoduleidunique"))
            .Where(u => u is { } id && siteMapOfApp.ContainsKey(id))
            .Select(u => siteMapOfApp[u!.Value])
            .Distinct())
        {
            Entity row = service.Retrieve("sitemap", siteMap, new ColumnSet("sitemapxml"));
            tablesOfSiteMap[siteMap] = SiteMapTables(row.GetAttributeValue<string>("sitemapxml"));
        }

        return apps
            .Select(app =>
            {
                Guid? unique = app.GetAttributeValue<Guid?>("appmoduleidunique");
                // null: no site map was found for the app; empty: its site map opens no table (pages, dashboards).
                string[]? tables = unique is { } u && siteMapOfApp.TryGetValue(u, out Guid siteMap) && tablesOfSiteMap.TryGetValue(siteMap, out string[]? found) ? found : null;
                return new EnvApp(
                    UniqueName: app.GetAttributeValue<string>("uniquename") ?? string.Empty,
                    Name: app.GetAttributeValue<string>("name") ?? string.Empty,
                    Managed: app.GetAttributeValue<bool?>("ismanaged") ?? false,
                    Enabled: app.GetAttributeValue<OptionSetValue>("statecode")?.Value is null or 0, // 0 active, 1 inactive
                    Tables: tables);
            })
            .OrderBy(a => a.Managed)
            .ThenBy(a => a.UniqueName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private const int SiteMapComponentType = 62;

    /// <summary>The distinct tables a site map's sub-areas open, sorted: their <c>Entity</c>, or the <c>etn</c> of a
    /// <c>Url</c> such as <c>/main.aspx?pagetype=entitylist&amp;etn=sla</c>; none when the XML cannot be read.</summary>
    internal static string[] SiteMapTables(string? siteMapXml)
    {
        if (string.IsNullOrWhiteSpace(siteMapXml))
        {
            return [];
        }

        try
        {
            return XDocument.Parse(siteMapXml!).Descendants()
                .Where(e => e.Name.LocalName == "SubArea")
                .Select(e => (e.Attribute("Entity")?.Value ?? EntityOfUrl(e.Attribute("Url")?.Value))?.Trim().ToLowerInvariant())
                .Where(t => !string.IsNullOrEmpty(t))
                .Select(t => t!)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToArray();
        }
        catch (XmlException)
        {
            return [];
        }
    }

    private static string? EntityOfUrl(string? url)
    {
        int query = url?.IndexOf('?') ?? -1;
        if (query < 0)
        {
            return null;
        }

        foreach (string pair in url!.Substring(query + 1).Split('&'))
        {
            int equals = pair.IndexOf('=');
            if (equals > 0 && string.Equals(pair.Substring(0, equals), "etn", StringComparison.OrdinalIgnoreCase))
            {
                return Uri.UnescapeDataString(pair.Substring(equals + 1));
            }
        }

        return null;
    }

    private static string? Aliased(Entity row, string name) =>
        row.GetAttributeValue<AliasedValue>(name)?.Value as string;
}
