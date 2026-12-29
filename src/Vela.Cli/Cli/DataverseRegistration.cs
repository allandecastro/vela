using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.ServiceModel;
using System.Text.Json;
using System.Threading;
using System.Xml.Linq;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.PowerPlatform.Dataverse.Client;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using static Vela.Cli.JsonReader;
using static Vela.Cli.DefinitionNormalizer;
using static Vela.Cli.DefinitionParser;
using static Vela.Cli.DiffEngine;

namespace Vela.Cli;

/// <summary> Reads live Dataverse registration state (assemblies, types, steps, custom APIs). </summary>
internal static partial class DataverseRegistration
{
    // Reads the live registration state of the given assemblies over one connection (the orchestration in
    // PlanApplyCommand owns the connection, so this is offline-testable through the IOrganizationService seam).
    // A missing assembly or an assembly without plugin types is the normal state of a first deployment, so it is
    // reported as information (Info), never as a warning (Diagnostics): --strict fails only on warnings.
    internal static RegistrationState ReadDataverseState(IOrganizationService service, string[] sourceAssemblies, SharedOptions options, JsonSerializerOptions jsonOptions, IReadOnlyList<RankStep>? localDesiredSteps = null, Action<string>? report = null)
{
    void Report(string phase) => report?.Invoke(phase);

    Report("Reading plugin steps and custom APIs...");
    AssembliesReadResult read = ReadAssembliesState(service, sourceAssemblies, jsonOptions);
    List<RegistrationItem> items = read.Items;
    List<string> diagnostics = read.Diagnostics;
    HashSet<Guid> ourPluginTypeIds = read.PluginTypeIds;

    // Stryker disable all : web resources are a work-in-progress preview, not mutation-gated yet
    // Web resources reconcile independently and only when a web resources root is given, so a plugin-only run
    // never reads (and therefore never deletes) them. Scoped to the target solution (componenttype 61).
    if (!string.IsNullOrWhiteSpace(options.WebResourcesRoot) && !string.IsNullOrWhiteSpace(options.SolutionUniqueName))
    {
        Report("Reading web resources...");
        items.AddRange(ReadWebResourcesInSolution(service, options.SolutionUniqueName!, jsonOptions));
    }
    // Stryker restore all

    // Advisory: warn when a step being deployed shares its rank with another step on the same message/stage
    // anywhere in the environment (execution order would be undefined). Only runs when the caller passes the local
    // desired steps.
    if (localDesiredSteps is { Count: > 0 })
    {
        Report("Checking execution-order collisions...");
        diagnostics.AddRange(BuildRankCollisionDiagnostics(service, localDesiredSteps, ourPluginTypeIds, read.Info));
    }

    return new RegistrationState(
        SourceAssemblies: read.FoundAssemblies.ToArray(),
        SourceAssemblyPayloads: [],
        PackagePayloads: [],
        GeneratedAtUtc: DateTime.UtcNow,
        Items: items.OrderBy(x => x.Kind, StringComparer.Ordinal).ThenBy(x => x.Type, StringComparer.Ordinal).ToArray(),
        Diagnostics: diagnostics.ToArray(),
        Info: read.Info.ToArray());
}

    // The per-assembly read over the IOrganizationService seam. FoundAssemblies holds only the assemblies actually
    // present in the org: a requested name absent from Dataverse is reported (Info) and kept OUT of the current
    // state, so the "current" assemblies never contradict a "not found" notice. Both notices (assembly not found,
    // assembly without plugin types) are Info: an empty environment is the expected state of a first deployment.
    internal sealed record AssembliesReadResult(List<string> FoundAssemblies, List<RegistrationItem> Items, List<string> Diagnostics, HashSet<Guid> PluginTypeIds, List<string> Info);

    internal static AssembliesReadResult ReadAssembliesState(IOrganizationService service, string[] sourceAssemblies, JsonSerializerOptions jsonOptions)
    {
        List<RegistrationItem> items = [];
        List<string> diagnostics = [];
        List<string> info = [];
        HashSet<Guid> pluginTypeIds = [];
        List<string> foundAssemblies = [];

        foreach (string assemblyName in sourceAssemblies)
        {
            Entity? pluginAssembly = GetPluginAssembly(service, assemblyName);
            if (pluginAssembly == null)
            {
                // No promise that apply creates it: an empty package (no plugin or Custom API) is not created.
                info.Add($"Plugin assembly '{assemblyName}' not found in Dataverse (first deployment).");
                continue;
            }

            // Present in the org (even if it has no plugin types yet), so it belongs in the current state.
            foundAssemblies.Add(assemblyName);

            Dictionary<Guid, string> pluginTypes = GetPluginTypes(service, pluginAssembly.Id);
            if (pluginTypes.Count == 0)
            {
                info.Add($"No plugin types found for assembly '{assemblyName}'.");
                continue;
            }

            pluginTypeIds.UnionWith(pluginTypes.Keys);
            items.AddRange(GetStepItems(service, pluginTypes, jsonOptions));

            // Do NOT demote a custom-API read failure to a diagnostic: treating it as "no custom APIs" would
            // make the diff see every local custom API as added and recreate APIs that already exist. Let it
            // propagate to the top-level handler so the run fails with a proper connection/parse exit code,
            // matching how the step read above surfaces errors.
            items.AddRange(GetCustomApiItems(service, pluginTypes, jsonOptions));
        }

        return new AssembliesReadResult(foundAssemblies, items, diagnostics, pluginTypeIds, info);
    }

    // Stryker disable all : the connection-bound client setup below (and CreateDataverseClient*) is live network
    // I/O, not exercisable offline: mutating it only yields NoCoverage noise.

    // The SDK's ServiceClient defaults MaxConnectionTimeout to 4 minutes. On a large org the up-front read
    // (plugin steps, custom APIs, and especially the environment-wide rank-check read of
    // sdkmessageprocessingstep) can exceed that, so raise the effective default to 10 minutes and let callers
    // override it with --timeout. MaxConnectionTimeout is a static (process-wide) TimeSpan, so it is set once
    // here before any ServiceClient is constructed.
    private const int DefaultConnectionTimeoutMinutes = 10;

    internal static ServiceClient CreateDataverseClient(SharedOptions options)
{
    ServiceClient.MaxConnectionTimeout = TimeSpan.FromMinutes(options.TimeoutMinutes ?? DefaultConnectionTimeoutMinutes);

    if (!string.IsNullOrEmpty(options.OAuthUrl) && options.OAuthToken != null)
    {
        // A provider, not a fixed token: the ServiceClient asks it before its requests, and it renews the token
        // near expiry, so a run longer than the token's lifetime does not fail with 401 mid-apply.
        DataverseTokenProvider tokenProvider = options.OAuthToken;
        string oauthUrl = options.OAuthUrl;
        ServiceClient client;
        try
        {
            client = new ServiceClient(new Uri(oauthUrl), TokenCallback(tokenProvider), useUniqueInstance: true);
        }
        catch (Exception ex) when (ex is not DataverseConnectionException)
        {
            // The SDK's ServiceClient constructor can throw on a bad token/endpoint. Surface it as a connection
            // failure (exit 6) rather than a generic parse error (exit 4).
            throw new DataverseConnectionException($"Dataverse connection failed: {ex.Message}", ex);
        }

        if (!client.IsReady)
        {
            string lastError = client.LastError;
            client.Dispose(); // release the connection the caller's using-block will never receive
            throw new DataverseConnectionException($"Dataverse connection failed: {lastError}");
        }
        return client;
    }
    return CreateDataverseClientFromConnectionString(options.ConnectionString!);
}

    // Stryker restore all

    // The ServiceClient token callback: it asks the provider on each call rather than capturing one token.
    internal static Func<string, Task<string>> TokenCallback(DataverseTokenProvider provider) => _ => provider.GetTokenAsync();

    // Stryker disable all : live network I/O, as above.
    internal static ServiceClient CreateDataverseClientFromConnectionString(string connectionString)
{
    ServiceClient client;
    try
    {
        client = new ServiceClient(connectionString);
    }
    catch (Exception ex) when (ex is not DataverseConnectionException)
    {
        // A bad secret/url makes the SDK's ServiceClient constructor throw before IsReady can be checked. Surface
        // it as a connection failure (exit 6), the documented code, instead of a generic parse error (exit 4).
        throw new DataverseConnectionException($"Dataverse connection failed: {ex.Message}", ex);
    }

    if (!client.IsReady)
    {
        string lastError = client.LastError;
        client.Dispose(); // release the connection the caller's using-block will never receive
        throw new DataverseConnectionException($"Dataverse connection failed: {lastError}");
    }

    return client;
}
    // Stryker restore all

    internal static Entity? GetPluginAssembly(IOrganizationService service, string assemblyName)
{
    QueryExpression query = new QueryExpression("pluginassembly")
    {
        ColumnSet = new ColumnSet("pluginassemblyid", "name", "createdon", "modifiedon", "packageid")
    };
    query.Criteria.AddCondition("name", ConditionOperator.Equal, assemblyName);
    Entity[] candidates = service.RetrieveAll(query).ToArray();
    if (candidates.Length == 0)
    {
        return null;
    }

    if (candidates.Length == 1)
    {
        return candidates[0];
    }

    Entity selected = candidates[0];
    int selectedTypeCount = GetPluginTypes(service, selected.Id).Count;
    DateTime selectedModifiedOn = selected.GetAttributeValue<DateTime?>("modifiedon")
        ?? selected.GetAttributeValue<DateTime?>("createdon")
        ?? DateTime.MinValue;

    foreach (Entity candidate in candidates.Skip(1))
    {
        int candidateTypeCount = GetPluginTypes(service, candidate.Id).Count;
        DateTime candidateModifiedOn = candidate.GetAttributeValue<DateTime?>("modifiedon")
            ?? candidate.GetAttributeValue<DateTime?>("createdon")
            ?? DateTime.MinValue;

        if (candidateTypeCount > selectedTypeCount ||
            (candidateTypeCount == selectedTypeCount && candidateModifiedOn > selectedModifiedOn))
        {
            selected = candidate;
            selectedTypeCount = candidateTypeCount;
            selectedModifiedOn = candidateModifiedOn;
        }
    }

    return selected;
}

    internal static Dictionary<Guid, string> GetPluginTypes(IOrganizationService service, Guid pluginAssemblyId)
{
    QueryExpression query = new QueryExpression("plugintype")
    {
        ColumnSet = new ColumnSet("plugintypeid", "typename")
    };
    query.Criteria.AddCondition("pluginassemblyid", ConditionOperator.Equal, pluginAssemblyId);

    Dictionary<Guid, string> result = new Dictionary<Guid, string>();
    foreach (Entity type in service.RetrieveAll(query))
    {
        string typeName = type.GetAttributeValue<string>("typename") ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(typeName))
        {
            result[type.Id] = typeName;
        }
    }

    return result;
}

    // Which of the given message names are Custom API unique names (case-insensitive). A Custom API's message name
    // equals its unique name, so this is the set used to recognize (and skip) the platform-managed internal
    // main-operation step of a Custom API when reading steps (A7). Only the candidate names are looked up, so the
    // read never scans every customapi in the environment and issues no query when there is no candidate.
    private static HashSet<string> GetCustomApiMessageNames(IOrganizationService service, IEnumerable<string> messageNames)
{
    return service.RetrieveAllInChunks(messageNames, chunk =>
        {
            QueryExpression query = new QueryExpression("customapi") { ColumnSet = new ColumnSet("uniquename") };
            query.Criteria.AddCondition("uniquename", ConditionOperator.In, chunk);
            return query;
        })
        .Select(e => e.GetAttributeValue<string>("uniquename"))
        .Where(n => !string.IsNullOrWhiteSpace(n))
        .Select(n => n!)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);
}

    internal static List<RegistrationItem> GetStepItems(IOrganizationService service, Dictionary<Guid, string> pluginTypes, JsonSerializerOptions jsonOptions)
{
    List<RegistrationItem> items = [];
    Guid[] pluginTypeIds = pluginTypes.Keys.ToArray();
    if (pluginTypeIds.Length == 0)
    {
        return items;
    }

    List<Entity> stepRows = service.RetrieveAllInChunks(pluginTypeIds, chunk =>
    {
        QueryExpression stepsQuery = new QueryExpression("sdkmessageprocessingstep")
        {
            ColumnSet = new ColumnSet("sdkmessageprocessingstepid", "eventhandler", "name", "description", "stage", "mode", "rank", "filteringattributes", "statecode", "configuration", "sdkmessageprocessingstepsecureconfigid", "impersonatinguserid", "supporteddeployment", "asyncautodelete")
        };
        stepsQuery.Criteria.AddCondition("eventhandler", ConditionOperator.In, chunk);

        LinkEntity messageLink = stepsQuery.AddLink("sdkmessage", "sdkmessageid", "sdkmessageid", JoinOperator.LeftOuter);
        messageLink.EntityAlias = "msg";
        messageLink.Columns = new ColumnSet("name");

        LinkEntity filterLink = stepsQuery.AddLink("sdkmessagefilter", "sdkmessagefilterid", "sdkmessagefilterid", JoinOperator.LeftOuter);
        filterLink.EntityAlias = "filter";
        filterLink.Columns = new ColumnSet("primaryobjecttypecode");
        return stepsQuery;
    });
    HashSet<string> customApiMessageNames = GetCustomApiMessageNames(
        service,
        stepRows.Where(x => (x.GetAttributeValue<OptionSetValue>("stage")?.Value ?? 0) == SdkConstants.PipelineStage.MainOperation)
            .Select(x => GetAliasedString(x, "msg.name"))
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x!));
    Dictionary<Guid, Entity[]> imagesByStep = GetStepImages(service, stepRows.Select(x => x.Id).ToArray());
    Dictionary<Guid, string> secureConfigsById = GetSecureConfigs(
        service,
        stepRows.Select(x => x.GetAttributeValue<EntityReference>("sdkmessageprocessingstepsecureconfigid")?.Id)
            .Where(x => x.HasValue)
            .Select(x => x!.Value)
            .Distinct()
            .ToArray());

    foreach (Entity step in stepRows)
    {
        Guid handlerId = step.GetAttributeValue<EntityReference>("eventhandler")?.Id ?? Guid.Empty;
        if (!pluginTypes.TryGetValue(handlerId, out string? pluginTypeName))
        {
            continue;
        }

        string message = GetAliasedString(step, "msg.name") ?? string.Empty;
        string entityLogicalName = GetAliasedString(step, "filter.primaryobjecttypecode") ?? string.Empty;
        int stage = step.GetAttributeValue<OptionSetValue>("stage")?.Value ?? 0;
        int mode = step.GetAttributeValue<OptionSetValue>("mode")?.Value ?? 0;

        // Skip only the internal Custom API handler step - the one whose message is a Custom API's unique name,
        // which the platform manages (verified live: it is a stage-30 step named "CustomApi '<uniquename>'
        // implementation" whose message equals the uniquename). A genuine user step at MainOperation on a standard
        // message (rare, and not producible via Vela's fluent API) is now kept so it diffs correctly instead of
        // showing as a perpetual "added" (A7).
        if (stage == SdkConstants.PipelineStage.MainOperation && customApiMessageNames.Contains(message))
        {
            continue;
        }

        // Normalize the live rank the same way the local/diff side does (DefinitionNormalizer), so an externally
        // set rank of 0/negative reads back clamped to 1 and does not diff as a spurious "changed".
        int executionOrder = NormalizeRegistrationRank(step.GetAttributeValue<int?>("rank") ?? 1);
        string? stepName = step.GetAttributeValue<string>("name");
        string keylessName = DefinitionNormalizer.BuildKeylessStepName(pluginTypeName, stage, mode, message, entityLogicalName);
        string stepKey = DefinitionParser.ResolveStepKey(step.GetAttributeValue<string>("description"), stepName, pluginTypeName, keylessName);
        string[] filteringAttributes = SplitCsv(step.GetAttributeValue<string>("filteringattributes"));
        bool enabled = (step.GetAttributeValue<OptionSetValue>("statecode")?.Value ?? 0) == 0;
        string unsecureConfig = step.GetAttributeValue<string>("configuration") ?? string.Empty;
        Guid? secureConfigId = step.GetAttributeValue<EntityReference>("sdkmessageprocessingstepsecureconfigid")?.Id;
        string secureConfig = secureConfigId.HasValue && secureConfigsById.TryGetValue(secureConfigId.Value, out string? secureValue)
            ? secureValue
            : string.Empty;
        Guid? impersonatingUserId = step.GetAttributeValue<EntityReference>("impersonatinguserid")?.Id;
        int supportedDeployment = step.GetAttributeValue<OptionSetValue>("supporteddeployment")?.Value ?? 0;

        Entity[] images = imagesByStep.TryGetValue(step.Id, out Entity[]? found) ? found : [];
        StepImage[] preImages = images
            .Where(x => (x.GetAttributeValue<OptionSetValue>("imagetype")?.Value ?? -1) is 0 or 2)
            .Select(ReadStepImage)
            .ToArray();
        StepImage[] postImages = images
            .Where(x => (x.GetAttributeValue<OptionSetValue>("imagetype")?.Value ?? -1) is 1 or 2)
            .Select(ReadStepImage)
            .ToArray();

        // Build the diff shape through the shared builder so the live read and the local definition
        // (DefinitionNormalizer.NormalizeStepDefinition) can't diverge. The name is the raw Dataverse
        // value here (the local side computes its expected name); everything else is identical by construction.
        JsonElement shape = DefinitionNormalizer.BuildStepShape(
            pluginTypeName,
            message,
            entityLogicalName,
            stepKey,
            stepName ?? string.Empty,
            DefinitionParser.StripStepKeyMarker(step.GetAttributeValue<string>("description")),
            stage,
            mode,
            executionOrder,
            filteringAttributes,
            preImages,
            postImages,
            enabled,
            unsecureConfig,
            DefinitionNormalizer.HashSecret(secureConfig),
            impersonatingUserId,
            supportedDeployment,
            jsonOptions,
            step.GetAttributeValue<bool?>("asyncautodelete") ?? false);

        // The row id travels with the item (outside the diffed shape), so a removed step is deleted by id (M1).
        items.Add(new RegistrationItem("step", pluginTypeName, shape) { LiveId = step.Id });
    }

    return items;
}

    private static StepImage ReadStepImage(Entity image) => new(
        image.GetAttributeValue<string>("entityalias") ?? string.Empty,
        SplitCsv(image.GetAttributeValue<string>("attributes")),
        image.GetAttributeValue<string>("messagepropertyname") ?? string.Empty);

    internal static Dictionary<Guid, Entity[]> GetStepImages(IOrganizationService service, Guid[] stepIds)
{
    Dictionary<Guid, List<Entity>> map = new Dictionary<Guid, List<Entity>>();
    if (stepIds.Length == 0)
    {
        return new Dictionary<Guid, Entity[]>();
    }

    List<Entity> imageRows = service.RetrieveAllInChunks(stepIds, chunk =>
    {
        QueryExpression imageQuery = new QueryExpression("sdkmessageprocessingstepimage")
        {
            ColumnSet = new ColumnSet("sdkmessageprocessingstepid", "imagetype", "entityalias", "attributes", "messagepropertyname")
        };
        imageQuery.Criteria.AddCondition("sdkmessageprocessingstepid", ConditionOperator.In, chunk);
        return imageQuery;
    });

    foreach (Entity image in imageRows)
    {
        Guid stepId = image.GetAttributeValue<EntityReference>("sdkmessageprocessingstepid")?.Id ?? Guid.Empty;
        if (stepId == Guid.Empty)
        {
            continue;
        }

        if (!map.TryGetValue(stepId, out List<Entity>? list))
        {
            list = [];
            map[stepId] = list;
        }

        list.Add(image);
    }

    return map.ToDictionary(x => x.Key, x => x.Value.ToArray());
}

    /// <summary>
    /// Batch-reads the secure configuration values for the supplied secure-config record ids. The
    /// value lives on a separate <c>sdkmessageprocessingstepsecureconfig</c> row linked from the step,
    /// so reading it back is what lets <c>plan</c> detect drift in the declared secure configuration.
    /// </summary>
    internal static Dictionary<Guid, string> GetSecureConfigs(IOrganizationService service, Guid[] secureConfigIds)
{
    Dictionary<Guid, string> map = new Dictionary<Guid, string>();
    if (secureConfigIds.Length == 0)
    {
        return map;
    }

    List<Entity> rows = service.RetrieveAllInChunks(secureConfigIds, chunk =>
    {
        QueryExpression query = new QueryExpression("sdkmessageprocessingstepsecureconfig")
        {
            ColumnSet = new ColumnSet("sdkmessageprocessingstepsecureconfigid", "secureconfig")
        };
        query.Criteria.AddCondition("sdkmessageprocessingstepsecureconfigid", ConditionOperator.In, chunk);
        return query;
    });

    foreach (Entity row in rows)
    {
        map[row.Id] = row.GetAttributeValue<string>("secureconfig") ?? string.Empty;
    }

    return map;
}

    internal static List<RegistrationItem> GetCustomApiItems(IOrganizationService service, Dictionary<Guid, string> pluginTypes, JsonSerializerOptions jsonOptions)
{
    List<RegistrationItem> items = [];
    Guid[] pluginTypeIds = pluginTypes.Keys.ToArray();
    if (pluginTypeIds.Length == 0)
    {
        return items;
    }

    List<Entity> apiRows = service.RetrieveAllInChunks(pluginTypeIds, chunk =>
    {
        QueryExpression apiQuery = new QueryExpression("customapi")
        {
            ColumnSet = new ColumnSet("customapiid", "uniquename", "displayname", "description", "isfunction", "boundentitylogicalname", "executeprivilegename", "isprivate", "allowedcustomprocessingsteptype", "bindingtype", "workflowsdkstepenabled", "plugintypeid")
        };
        apiQuery.Criteria.AddCondition("plugintypeid", ConditionOperator.In, chunk);
        return apiQuery;
    });

    Guid[] apiIds = apiRows.Select(x => x.Id).ToArray();
    Dictionary<Guid, CustomApiParameterApplyDefinition[]> requestParams = GetCustomApiRequestParameters(service, apiIds);
    Dictionary<Guid, CustomApiParameterApplyDefinition[]> responseParams = GetCustomApiResponseParameters(service, apiIds);

    foreach (Entity api in apiRows)
    {
        Guid pluginTypeId = api.GetAttributeValue<EntityReference>("plugintypeid")?.Id ?? Guid.Empty;
        string pluginTypeName = pluginTypes.TryGetValue(pluginTypeId, out string? resolved) ? resolved : string.Empty;

        string uniqueName = api.GetAttributeValue<string>("uniquename") ?? string.Empty;
        string displayName = api.GetAttributeValue<string>("displayname") ?? string.Empty;
        string description = api.GetAttributeValue<string>("description") ?? string.Empty;
        bool isFunction = api.GetAttributeValue<bool?>("isfunction") ?? false;
        string? boundEntityLogicalName = api.GetAttributeValue<string>("boundentitylogicalname");
        string? executePrivilegeName = api.GetAttributeValue<string>("executeprivilegename");
        bool isPrivate = api.GetAttributeValue<bool?>("isprivate") ?? false;
        int allowedCustomProcessingStepType = api.GetAttributeValue<OptionSetValue>("allowedcustomprocessingsteptype")?.Value ?? 0;
        int bindingType = api.GetAttributeValue<OptionSetValue>("bindingtype")?.Value ?? 0;
        bool isBound = bindingType != 0;
        bool workflowSdkStepEnabled = api.GetAttributeValue<bool?>("workflowsdkstepenabled") ?? false;

        object[] inputParameters = requestParams.TryGetValue(api.Id, out var input)
            ? input.OrderBy(x => x.Name, StringComparer.Ordinal)
                .Select(x => CustomApiShape.InputParameter(x.Name, x.IsOptional, x.ParameterTypeName, x.IsCollection, x.LogicalEntityName, x.UniqueName, x.Description))
                .ToArray()
            : [];
        object[] outputParameters = responseParams.TryGetValue(api.Id, out var output)
            ? output.OrderBy(x => x.Name, StringComparer.Ordinal)
                .Select(x => CustomApiShape.OutputParameter(x.Name, x.ParameterTypeName, x.IsCollection, x.LogicalEntityName, x.UniqueName, x.Description))
                .ToArray()
            : [];

        object shape = CustomApiShape.Build(
            pluginTypeName, uniqueName, displayName, description, isFunction, isBound, boundEntityLogicalName, executePrivilegeName,
            isPrivate, allowedCustomProcessingStepType, bindingType, workflowSdkStepEnabled, inputParameters, outputParameters);

        items.Add(new RegistrationItem("custom-api", uniqueName, JsonSerializer.SerializeToElement(shape, jsonOptions)));
    }

    return items;
}

    internal static Dictionary<Guid, CustomApiParameterApplyDefinition[]> GetCustomApiRequestParameters(IOrganizationService service, Guid[] apiIds)
{
    Dictionary<Guid, List<CustomApiParameterApplyDefinition>> map = new Dictionary<Guid, List<CustomApiParameterApplyDefinition>>();
    if (apiIds.Length == 0)
    {
        return new Dictionary<Guid, CustomApiParameterApplyDefinition[]>();
    }

    List<Entity> rows = service.RetrieveAllInChunks(apiIds, chunk =>
    {
        QueryExpression query = new QueryExpression("customapirequestparameter")
        {
            ColumnSet = new ColumnSet("customapiid", "name", "isoptional", "type", "logicalentityname", "uniquename", "description")
        };
        query.Criteria.AddCondition("customapiid", ConditionOperator.In, chunk);
        return query;
    });

    foreach (Entity row in rows)
    {
        Guid apiId = row.GetAttributeValue<EntityReference>("customapiid")?.Id ?? Guid.Empty;
        if (apiId == Guid.Empty)
        {
            continue;
        }

        string name = row.GetAttributeValue<string>("name") ?? string.Empty;
        if (string.IsNullOrWhiteSpace(name))
        {
            continue;
        }

        bool isOptional = row.GetAttributeValue<bool?>("isoptional") ?? false;
        int typeCode = row.GetAttributeValue<OptionSetValue>("type")?.Value ?? 10;
        string? logicalEntityName = row.GetAttributeValue<string>("logicalentityname");
        (string typeName, bool isCollection) = ResolveCustomApiTypeName(typeCode, logicalEntityName);
        string uniqueName = row.GetAttributeValue<string>("uniquename") ?? string.Empty;
        if (!map.TryGetValue(apiId, out List<CustomApiParameterApplyDefinition>? list))
        {
            list = [];
            map[apiId] = list;
        }

        list.Add(new CustomApiParameterApplyDefinition(name, isOptional, typeName, isCollection, logicalEntityName, uniqueName, row.GetAttributeValue<string>("description") ?? string.Empty));
    }

    return map.ToDictionary(x => x.Key, x => x.Value.ToArray());
}

    internal static Dictionary<Guid, CustomApiParameterApplyDefinition[]> GetCustomApiResponseParameters(IOrganizationService service, Guid[] apiIds)
{
    Dictionary<Guid, List<CustomApiParameterApplyDefinition>> map = new Dictionary<Guid, List<CustomApiParameterApplyDefinition>>();
    if (apiIds.Length == 0)
    {
        return new Dictionary<Guid, CustomApiParameterApplyDefinition[]>();
    }

    List<Entity> rows = service.RetrieveAllInChunks(apiIds, chunk =>
    {
        QueryExpression query = new QueryExpression("customapiresponseproperty")
        {
            ColumnSet = new ColumnSet("customapiid", "name", "type", "logicalentityname", "uniquename", "description")
        };
        query.Criteria.AddCondition("customapiid", ConditionOperator.In, chunk);
        return query;
    });

    foreach (Entity row in rows)
    {
        Guid apiId = row.GetAttributeValue<EntityReference>("customapiid")?.Id ?? Guid.Empty;
        if (apiId == Guid.Empty)
        {
            continue;
        }

        string name = row.GetAttributeValue<string>("name") ?? string.Empty;
        if (string.IsNullOrWhiteSpace(name))
        {
            continue;
        }

        int typeCode = row.GetAttributeValue<OptionSetValue>("type")?.Value ?? 10;
        string? logicalEntityName = row.GetAttributeValue<string>("logicalentityname");
        (string typeName, bool isCollection) = ResolveCustomApiTypeName(typeCode, logicalEntityName);
        string uniqueName = row.GetAttributeValue<string>("uniquename") ?? string.Empty;
        if (!map.TryGetValue(apiId, out List<CustomApiParameterApplyDefinition>? list))
        {
            list = [];
            map[apiId] = list;
        }

        list.Add(new CustomApiParameterApplyDefinition(name, false, typeName, isCollection, logicalEntityName, uniqueName, row.GetAttributeValue<string>("description") ?? string.Empty));
    }

    return map.ToDictionary(x => x.Key, x => x.Value.ToArray());
}

    // Dataverse error code returned when deleting a record that no longer exists (0x80040217).
    internal const int ObjectDoesNotExistErrorCode = -2147220969;

    /// <summary>
    /// Deletes a record but treats an already-deleted record as success, so a resumed apply that
    /// re-runs a delete it already completed (or that lost a race) stays idempotent. Detection is by
    /// Dataverse fault error code, not exception message text, so it is locale/SDK-wording independent.
    /// </summary>
    internal static void DeleteIfExists(IOrganizationService service, string entityLogicalName, Guid id)
{
    try
    {
        service.Delete(entityLogicalName, id);
    }
    catch (FaultException<OrganizationServiceFault> ex) when (ex.Detail?.ErrorCode == ObjectDoesNotExistErrorCode)
    {
        // Already gone — nothing to do.
    }
}

}
