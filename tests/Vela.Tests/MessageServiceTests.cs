using System;
using System.Text;
using System.Xml.Linq;
using Vela.Caching;
using Vela.Context;
using Vela.Localization;
using Vela.Plugin;
using Vela.Testing;
using Microsoft.Xrm.Sdk;
using Xunit;

namespace Vela.Tests;

/// <summary>
/// Message service (i18n): language resolution from <c>usersettings.uilanguageid</c> with a default fallback,
/// source ordering, parameterized formatting, the dictionary and Dataverse-table sources, and the context
/// helpers (<c>GetMessage</c> / <c>TryGetMessage</c> / <c>BusinessError</c>). Rows are seeded into the in-memory
/// org and read through the context's system service, mirroring <see cref="EnvironmentVariableTests"/>.
/// </summary>
public sealed class MessageServiceTests
{
    [Fact]
    public void The_Source_Types_Live_In_Vela_Messages_And_Vela_Plugins_Forwards_Them()
    {
        // In Vela.Messages, so a Shared project (net48 and net10.0) can hold a project's message texts.
        Assert.Equal("Vela.Messages", typeof(IMessageSource).Assembly.GetName().Name);
        Assert.Equal("Vela.Messages", typeof(DictionaryMessageSource).Assembly.GetName().Name);

        // An assembly compiled against an earlier Vela.Plugins names them there: the forwards resolve them.
        Assert.Same(typeof(IMessageSource), Type.GetType("Vela.Localization.IMessageSource, Vela.Plugins", throwOnError: true));
        Assert.Same(typeof(DictionaryMessageSource), Type.GetType("Vela.Localization.DictionaryMessageSource, Vela.Plugins", throwOnError: true));
    }

    private static readonly Guid User = Guid.NewGuid();
    private static readonly Guid Org = Guid.NewGuid();

    private static Entity UserSettings(int uiLanguageId) =>
        new Entity("usersettings", Guid.NewGuid())
        {
            ["systemuserid"] = User,
            ["uilanguageid"] = uiLanguageId,
        };

    private static Entity Label(string key, int lcid, string value) =>
        new Entity("vela_label", Guid.NewGuid())
        {
            ["vela_key"] = key,
            ["vela_lcid"] = lcid,
            ["vela_value"] = value,
        };

    // A String (RESX) web resource row: name follows the platform convention <base>.<LCID>.resx and content is the
    // base64 of the resx XML. BuildResx produces a minimal but valid resx document.
    private static Entity WebResource(string name, string base64Content) =>
        new Entity("webresource", Guid.NewGuid())
        {
            ["name"] = name,
            ["content"] = base64Content,
        };

    private static string Resx(params (string name, string value)[] entries)
    {
        XElement root = new XElement("root");
        foreach ((string name, string value) in entries)
        {
            root.Add(new XElement("data", new XAttribute("name", name), new XElement("value", value)));
        }

        return Convert.ToBase64String(Encoding.UTF8.GetBytes(new XDocument(root).ToString()));
    }

    private static string Base64(string raw) => Convert.ToBase64String(Encoding.UTF8.GetBytes(raw));

    private static ILocalPluginContext Context(params Entity[] rows)
    {
        var crm = new InMemoryOrganizationService().Seed(rows);
        return new PluginContextBuilder()
            .WithSystemService(crm)
            .WithInitiatingUserId(User)
            .WithOrganizationId(Org)
            .Build();
    }

    private static MessageService Service(ILocalPluginContext ctx) => new MessageService(ctx, new PluginCacheService());

    // ---- Language resolution ----------------------------------------------------------------------

    // #700: GetMessage caches the user's language across executions for LanguageCacheDuration (5 minutes by
    // default), so a run does not query usersettings each time; a changed setting applies once it expires.
    [Fact]
    public void The_users_language_is_cached_across_executions_for_five_minutes()
    {
        DateTime now = new DateTime(2026, 12, 28, 12, 0, 0, DateTimeKind.Utc);
        PluginCacheService cache = PluginCacheService.OnClock(() => now);
        Entity settings = UserSettings(1036);
        InMemoryOrganizationService crm = new InMemoryOrganizationService().Seed(settings);

        Assert.Equal("Bonjour", Execution(crm, cache).GetMessage("GREETING"));
        crm.Update(new Entity("usersettings", settings.Id) { ["uilanguageid"] = 1033 });

        now = now.AddMinutes(4);
        Assert.Equal("Bonjour", Execution(crm, cache).GetMessage("GREETING"));
        Assert.True(Execution(crm, cache).TryGetMessage("GREETING", out string? cached));
        Assert.Equal("Bonjour", cached);

        now = now.AddMinutes(2);
        Assert.Equal("Hello", Execution(crm, cache).GetMessage("GREETING"));
    }

    // #794 review: the cache holds the user's own setting only; the fallback (organization, then the service's
    // DefaultLanguageCode) is applied per service, so two plugins with different defaults do not share a language.
    [Fact]
    public void The_language_cache_does_not_hold_another_services_default_language()
    {
        PluginCacheService cache = new PluginCacheService();
        InMemoryOrganizationService crm = new InMemoryOrganizationService();

        MessageService french = Execution(crm, cache);
        french.DefaultLanguageCode = 1036;
        Assert.Equal("Bonjour", french.GetMessage("GREETING"));

        Assert.Equal("Hello", Execution(crm, cache).GetMessage("GREETING"));
    }

    [Fact]
    public void Without_a_language_cache_duration_each_execution_reads_the_users_language()
    {
        PluginCacheService cache = new PluginCacheService();
        Entity settings = UserSettings(1036);
        InMemoryOrganizationService crm = new InMemoryOrganizationService().Seed(settings);

        MessageService first = Execution(crm, cache);
        Assert.Equal(TimeSpan.FromMinutes(5), first.LanguageCacheDuration);
        first.LanguageCacheDuration = null;
        Assert.Equal("Bonjour", first.GetMessage("GREETING"));
        crm.Update(new Entity("usersettings", settings.Id) { ["uilanguageid"] = 1033 });

        MessageService second = Execution(crm, cache);
        second.LanguageCacheDuration = null;
        Assert.Equal("Hello", second.GetMessage("GREETING"));
    }

    private static MessageService Execution(InMemoryOrganizationService crm, PluginCacheService cache)
    {
        ILocalPluginContext ctx = new PluginContextBuilder()
            .WithSystemService(crm)
            .WithInitiatingUserId(User)
            .WithOrganizationId(Org)
            .Build();
        MessageService service = new MessageService(ctx, cache);
        service.AddSource(new DictionaryMessageSource()
            .Add(1033, "GREETING", "Hello")
            .Add(1036, "GREETING", "Bonjour"));
        return service;
    }

    [Fact]
    public void Resolves_the_message_in_the_users_language()
    {
        ILocalPluginContext ctx = Context(UserSettings(1036));
        MessageService svc = Service(ctx);
        svc.AddSource(new DictionaryMessageSource()
            .Add(1033, "GREETING", "Hello")
            .Add(1036, "GREETING", "Bonjour"));

        Assert.Equal("Bonjour", svc.GetMessage("GREETING"));
    }

    [Fact]
    public void Falls_back_to_the_default_language_when_the_user_language_has_no_template()
    {
        ILocalPluginContext ctx = Context(UserSettings(1036));
        MessageService svc = Service(ctx);
        svc.AddSource(new DictionaryMessageSource().Add(1033, "GREETING", "Hello")); // no 1036 entry

        Assert.Equal("Hello", svc.GetMessage("GREETING"));
    }

    [Fact]
    public void Falls_back_to_the_default_language_code_when_no_user_setting_exists()
    {
        ILocalPluginContext ctx = Context(); // no usersettings row seeded
        MessageService svc = Service(ctx);
        svc.AddSource(new DictionaryMessageSource().Add(1033, "GREETING", "Hello"));

        Assert.Equal(1033, svc.ResolveUserLanguageCode());
        Assert.Equal("Hello", svc.GetMessage("GREETING"));
    }

    [Fact]
    public void Honors_a_custom_default_language_code()
    {
        ILocalPluginContext ctx = Context(); // no usersettings
        MessageService svc = Service(ctx);
        svc.DefaultLanguageCode = 1036;
        svc.AddSource(new DictionaryMessageSource().Add(1036, "GREETING", "Bonjour"));

        Assert.Equal("Bonjour", svc.GetMessage("GREETING"));
    }

    // ---- Formatting -------------------------------------------------------------------------------

    [Fact]
    public void Formats_the_template_with_arguments()
    {
        ILocalPluginContext ctx = Context(UserSettings(1033));
        MessageService svc = Service(ctx);
        svc.AddSource(new DictionaryMessageSource().Add(1033, "ERR_REQUIRED", "The field {0} is required."));

        Assert.Equal("The field name is required.", svc.GetMessage("ERR_REQUIRED", "name"));
    }

    // ---- Source ordering --------------------------------------------------------------------------

    [Fact]
    public void First_source_with_a_template_wins()
    {
        ILocalPluginContext ctx = Context(UserSettings(1033));
        MessageService svc = Service(ctx);
        svc.AddSource(new DictionaryMessageSource().Add(1033, "KEY", "first"));
        svc.AddSource(new DictionaryMessageSource().Add(1033, "KEY", "second"));

        Assert.Equal("first", svc.GetMessage("KEY"));
    }

    // ---- Missing-key policy -----------------------------------------------------------------------

    [Fact]
    public void GetMessage_throws_for_an_unknown_key()
    {
        ILocalPluginContext ctx = Context(UserSettings(1033));
        MessageService svc = Service(ctx);

        Assert.Throws<InvalidPluginExecutionException>(() => svc.GetMessage("MISSING"));
    }

    [Fact]
    public void TryGetMessage_returns_false_for_an_unknown_key()
    {
        ILocalPluginContext ctx = Context(UserSettings(1033));
        MessageService svc = Service(ctx);

        Assert.False(svc.TryGetMessage("MISSING", out string? message));
        Assert.Null(message);
    }

    [Fact]
    public void GetMessageIn_resolves_an_explicit_language()
    {
        ILocalPluginContext ctx = Context(UserSettings(1033));
        MessageService svc = Service(ctx);
        svc.AddSource(new DictionaryMessageSource().Add(1036, "GREETING", "Bonjour"));

        Assert.Equal("Bonjour", svc.GetMessageIn(1036, "GREETING"));
    }

    // ---- Dataverse table source -------------------------------------------------------------------

    [Fact]
    public void Reads_templates_from_a_dataverse_labels_table()
    {
        ILocalPluginContext ctx = Context(
            UserSettings(1036),
            Label("GREETING", 1033, "Hello"),
            Label("GREETING", 1036, "Bonjour {0}"));
        MessageService svc = Service(ctx);
        svc.AddSource(new DataverseTableMessageSource(ctx, new PluginCacheService(), "vela_label", "vela_key", "vela_lcid", "vela_value"));

        Assert.Equal("Bonjour Alice", svc.GetMessage("GREETING", "Alice"));
    }

    // ---- RESX web-resource source -----------------------------------------------------------------

    [Fact]
    public void Reads_templates_from_a_resx_web_resource_in_the_users_language()
    {
        ILocalPluginContext ctx = Context(
            UserSettings(1036),
            WebResource("acme_messages.1033.resx", Resx(("GREETING", "Hello {0}"))),
            WebResource("acme_messages.1036.resx", Resx(("GREETING", "Bonjour {0}"))));
        MessageService svc = Service(ctx);
        svc.AddSource(new ResxWebResourceMessageSource(ctx, new PluginCacheService(), "acme_messages"));

        Assert.Equal("Bonjour Alice", svc.GetMessage("GREETING", "Alice"));
    }

    [Fact]
    public void Resx_source_falls_back_to_the_base_language_when_the_user_resx_is_absent()
    {
        // Only the 1033 resource exists; a 1036 user resolves through the service's default-language fallback,
        // which asks this source for <base>.1033.resx.
        ILocalPluginContext ctx = Context(
            UserSettings(1036),
            WebResource("acme_messages.1033.resx", Resx(("GREETING", "Hello"))));
        MessageService svc = Service(ctx);
        svc.AddSource(new ResxWebResourceMessageSource(ctx, new PluginCacheService(), "acme_messages"));

        Assert.Equal("Hello", svc.GetMessage("GREETING"));
    }

    [Fact]
    public void Resx_source_skips_typed_and_binary_entries()
    {
        // A <data> with a type/mimetype is a typed/binary resource (image, ...), not a string template.
        XElement root = new XElement("root",
            new XElement("data", new XAttribute("name", "IMG"), new XAttribute("type", "System.Byte[], mscorlib"), new XElement("value", "AAAA")),
            new XElement("data", new XAttribute("name", "GREETING"), new XElement("value", "Hello")));
        string content = Convert.ToBase64String(Encoding.UTF8.GetBytes(new XDocument(root).ToString()));
        ILocalPluginContext ctx = Context(UserSettings(1033), WebResource("acme_messages.1033.resx", content));
        var source = new ResxWebResourceMessageSource(ctx, new PluginCacheService(), "acme_messages");

        Assert.True(source.TryGetTemplate("GREETING", 1033, out string? greeting));
        Assert.Equal("Hello", greeting);
        Assert.False(source.TryGetTemplate("IMG", 1033, out _));
    }

    [Fact]
    public void Resx_source_returns_no_template_when_the_web_resource_is_absent()
    {
        ILocalPluginContext ctx = Context(UserSettings(1033)); // no webresource row seeded
        var source = new ResxWebResourceMessageSource(ctx, new PluginCacheService(), "acme_messages");

        Assert.False(source.TryGetTemplate("GREETING", 1033, out string? template));
        Assert.Null(template);
    }

    [Fact]
    public void Resx_source_reads_a_utf16_encoded_resource()
    {
        // A resx exported as UTF-16 must be read via its byte-order mark, not force-decoded as UTF-8 (which would
        // corrupt it). Build UTF-16 bytes with a BOM and confirm the accented value round-trips intact.
        string xml = new XDocument(new XElement("root",
            new XElement("data", new XAttribute("name", "K"), new XElement("value", "Validé")))).ToString();
        byte[] preamble = Encoding.Unicode.GetPreamble();
        byte[] body = Encoding.Unicode.GetBytes(xml);
        byte[] bytes = new byte[preamble.Length + body.Length];
        Buffer.BlockCopy(preamble, 0, bytes, 0, preamble.Length);
        Buffer.BlockCopy(body, 0, bytes, preamble.Length, body.Length);

        ILocalPluginContext ctx = Context(UserSettings(1033), WebResource("acme_messages.1033.resx", Convert.ToBase64String(bytes)));
        var source = new ResxWebResourceMessageSource(ctx, new PluginCacheService(), "acme_messages");

        Assert.True(source.TryGetTemplate("K", 1033, out string? value));
        Assert.Equal("Validé", value);
    }

    [Fact]
    public void Resx_source_degrades_gracefully_on_malformed_content()
    {
        // Valid base64 but not valid resx XML: must not throw; resolution falls through (no template).
        ILocalPluginContext ctx = Context(UserSettings(1033), WebResource("acme_messages.1033.resx", Base64("<<< not xml")));
        var source = new ResxWebResourceMessageSource(ctx, new PluginCacheService(), "acme_messages");

        Assert.False(source.TryGetTemplate("GREETING", 1033, out _));
    }

    [Fact]
    public void Resx_source_caches_across_executions()
    {
        // One cache shared by two executions (same org). The first populates it; the second has DIFFERENT backing
        // content, so reading the first value back proves the second execution hit the cache instead of re-reading.
        var cache = new PluginCacheService();

        ILocalPluginContext first = Context(
            UserSettings(1033),
            WebResource("acme_messages.1033.resx", Resx(("K", "first"))));
        MessageService firstSvc = Service(first);
        firstSvc.AddSource(new ResxWebResourceMessageSource(first, cache, "acme_messages", cacheFor: TimeSpan.FromMinutes(5)));
        Assert.Equal("first", firstSvc.GetMessage("K")); // populates the shared cache

        ILocalPluginContext second = Context(
            UserSettings(1033),
            WebResource("acme_messages.1033.resx", Resx(("K", "second"))));
        MessageService secondSvc = Service(second);
        secondSvc.AddSource(new ResxWebResourceMessageSource(second, cache, "acme_messages", cacheFor: TimeSpan.FromMinutes(5)));
        Assert.Equal("first", secondSvc.GetMessage("K")); // cache hit: the second execution did not re-read "second"
    }

    [Fact]
    public void ResxWebResourceMessageSource_rejects_missing_configuration()
    {
        ILocalPluginContext ctx = Context();
        var cache = new PluginCacheService();
        Assert.Throws<ArgumentException>(() => new ResxWebResourceMessageSource(ctx, cache, ""));
        Assert.Throws<ArgumentNullException>(() => new ResxWebResourceMessageSource(null!, cache, "acme_messages"));
        Assert.Throws<ArgumentNullException>(() => new ResxWebResourceMessageSource(ctx, null!, "acme_messages"));
    }

    [Fact]
    public void Resx_source_TryGetTemplate_rejects_an_empty_key()
    {
        ILocalPluginContext ctx = Context(UserSettings(1033));
        var source = new ResxWebResourceMessageSource(ctx, new PluginCacheService(), "acme_messages");

        Assert.False(source.TryGetTemplate("", 1033, out string? template));
        Assert.Null(template);
    }

    // ---- Context helpers --------------------------------------------------------------------------

    [Fact]
    public void Context_GetMessage_uses_the_registered_service()
    {
        ILocalPluginContext ctx = Context(UserSettings(1036));
        ctx.GetRequiredService<IMessageService>()
            .AddSource(new DictionaryMessageSource().Add(1036, "GREETING", "Bonjour"));

        Assert.Equal("Bonjour", ctx.GetMessage("GREETING"));
    }

    [Fact]
    public void Context_BusinessError_carries_the_localized_message()
    {
        ILocalPluginContext ctx = Context(UserSettings(1036));
        ctx.GetRequiredService<IMessageService>()
            .AddSource(new DictionaryMessageSource().Add(1036, "ERR_X", "Le champ {0} est requis."));

        PluginBusinessException error = ctx.BusinessError("ERR_X", "nom");

        Assert.Equal("Le champ nom est requis.", error.Message);
    }

    // ---- Dictionary source guards -----------------------------------------------------------------

    [Fact]
    public void DictionaryMessageSource_rejects_an_empty_key()
    {
        Assert.Throws<ArgumentException>(() => new DictionaryMessageSource().Add(1033, "", "x"));
    }

    [Fact]
    public void DictionaryMessageSource_TryGetTemplate_finds_and_misses()
    {
        var source = new DictionaryMessageSource().Add(1033, "KEY", "value");

        Assert.True(source.TryGetTemplate("KEY", 1033, out string? found));
        Assert.Equal("value", found);
        Assert.False(source.TryGetTemplate("KEY", 1036, out _));
        Assert.False(source.TryGetTemplate("OTHER", 1033, out _));
        Assert.False(source.TryGetTemplate("", 1033, out _));
    }

    [Fact]
    public void DictionaryMessageSource_rejects_a_null_template()
    {
        Assert.Throws<ArgumentNullException>(() => new DictionaryMessageSource().Add(1033, "KEY", null!));
    }

    [Fact]
    public void DictionaryMessageSource_adds_a_whole_map_for_a_language()
    {
        var source = new DictionaryMessageSource().Add(1036, new System.Collections.Generic.Dictionary<string, string>
        {
            ["A"] = "Un",
            ["B"] = "Deux",
        });

        Assert.True(source.TryGetTemplate("A", 1036, out string? a));
        Assert.Equal("Un", a);
        Assert.True(source.TryGetTemplate("B", 1036, out string? b));
        Assert.Equal("Deux", b);
    }

    [Fact]
    public void AddSource_rejects_null()
    {
        ILocalPluginContext ctx = Context();
        Assert.Throws<ArgumentNullException>(() => Service(ctx).AddSource(null!));
    }

    // ---- Language column shapes on the labels table -----------------------------------------------

    [Theory]
    [InlineData("optionset")]
    [InlineData("long")]
    [InlineData("string")]
    public void Labels_table_reads_the_language_column_as_number_choice_long_or_text(string shape)
    {
        object lcid = shape switch
        {
            "optionset" => new OptionSetValue(1036),
            "long" => 1036L,
            "string" => "1036",
            _ => 1036,
        };
        var label = new Entity("vela_label", Guid.NewGuid())
        {
            ["vela_key"] = "GREETING",
            ["vela_lcid"] = lcid,
            ["vela_value"] = "Bonjour",
        };
        ILocalPluginContext ctx = Context(UserSettings(1036), label);
        MessageService svc = Service(ctx);
        svc.AddSource(new DataverseTableMessageSource(ctx, new PluginCacheService(), "vela_label", "vela_key", "vela_lcid", "vela_value"));

        Assert.Equal("Bonjour", svc.GetMessage("GREETING"));
    }

    [Fact]
    public void Labels_table_skips_rows_missing_a_key_or_value()
    {
        var noKey = new Entity("vela_label", Guid.NewGuid()) { ["vela_lcid"] = 1033, ["vela_value"] = "orphan" };
        var noValue = new Entity("vela_label", Guid.NewGuid()) { ["vela_key"] = "K", ["vela_lcid"] = 1033 };
        var good = new Entity("vela_label", Guid.NewGuid()) { ["vela_key"] = "K", ["vela_lcid"] = 1033, ["vela_value"] = "kept" };
        ILocalPluginContext ctx = Context(UserSettings(1033), noKey, noValue, good);
        MessageService svc = Service(ctx);
        svc.AddSource(new DataverseTableMessageSource(ctx, new PluginCacheService(), "vela_label", "vela_key", "vela_lcid", "vela_value"));

        Assert.Equal("kept", svc.GetMessage("K"));
    }

    [Fact]
    public void DataverseTableMessageSource_rejects_missing_configuration()
    {
        ILocalPluginContext ctx = Context();
        var cache = new PluginCacheService();
        Assert.Throws<ArgumentException>(() => new DataverseTableMessageSource(ctx, cache, "", "k", "l", "v"));
        Assert.Throws<ArgumentException>(() => new DataverseTableMessageSource(ctx, cache, "t", "", "l", "v"));
        Assert.Throws<ArgumentException>(() => new DataverseTableMessageSource(ctx, cache, "t", "k", "", "v"));
        Assert.Throws<ArgumentException>(() => new DataverseTableMessageSource(ctx, cache, "t", "k", "l", ""));
        Assert.Throws<ArgumentNullException>(() => new DataverseTableMessageSource(null!, cache, "t", "k", "l", "v"));
        Assert.Throws<ArgumentNullException>(() => new DataverseTableMessageSource(ctx, null!, "t", "k", "l", "v"));
    }

    [Fact]
    public void DataverseTableMessageSource_TryGetTemplate_rejects_an_empty_key()
    {
        ILocalPluginContext ctx = Context();
        var source = new DataverseTableMessageSource(ctx, new PluginCacheService(), "vela_label", "vela_key", "vela_lcid", "vela_value");
        Assert.False(source.TryGetTemplate("", 1033, out string? template));
        Assert.Null(template);
    }

    [Fact]
    public void DictionaryMessageSource_Add_map_rejects_null()
    {
        Assert.Throws<ArgumentNullException>(() => new DictionaryMessageSource().Add(1033, null!));
    }

    [Fact]
    public void Labels_table_treats_a_row_without_a_language_as_language_zero()
    {
        var row = new Entity("vela_label", Guid.NewGuid()) { ["vela_key"] = "K", ["vela_value"] = "neutral" }; // no vela_lcid
        ILocalPluginContext ctx = Context(row);
        MessageService svc = Service(ctx);
        svc.AddSource(new DataverseTableMessageSource(ctx, new PluginCacheService(), "vela_label", "vela_key", "vela_lcid", "vela_value"));

        Assert.Equal("neutral", svc.GetMessageIn(0, "K"));
    }

    [Fact]
    public void A_zero_ui_language_setting_falls_back_to_the_default()
    {
        ILocalPluginContext ctx = Context(UserSettings(0));
        MessageService svc = Service(ctx);
        svc.AddSource(new DictionaryMessageSource().Add(1033, "K", "default"));

        Assert.Equal(1033, svc.ResolveUserLanguageCode());
        Assert.Equal("default", svc.GetMessage("K"));
    }

    // ---- Caching ----------------------------------------------------------------------------------

    [Fact]
    public void Labels_table_can_cache_across_executions()
    {
        var label = new Entity("vela_label", Guid.NewGuid()) { ["vela_key"] = "K", ["vela_lcid"] = 1033, ["vela_value"] = "cached" };
        ILocalPluginContext ctx = Context(UserSettings(1033), label);
        MessageService svc = Service(ctx);
        svc.AddSource(new DataverseTableMessageSource(ctx, new PluginCacheService(), "vela_label", "vela_key", "vela_lcid", "vela_value", cacheFor: TimeSpan.FromMinutes(5)));

        Assert.Equal("cached", svc.GetMessage("K"));
        Assert.Equal("cached", svc.GetMessage("K")); // second read hits the cache
    }

    [Fact]
    public void ResolveUserLanguageCode_can_cache_across_executions()
    {
        ILocalPluginContext ctx = Context(UserSettings(1036));
        MessageService svc = Service(ctx);

        Assert.Equal(1036, svc.ResolveUserLanguageCode(TimeSpan.FromMinutes(5)));
        Assert.Equal(1036, svc.ResolveUserLanguageCode(TimeSpan.FromMinutes(5)));
    }

    // ---- Formatting culture edge cases ------------------------------------------------------------

    [Fact]
    public void Formats_with_the_invariant_culture_for_language_zero()
    {
        ILocalPluginContext ctx = Context();
        MessageService svc = Service(ctx);
        svc.AddSource(new DictionaryMessageSource().Add(0, "N", "Value {0}"));

        Assert.Equal("Value 5", svc.GetMessageIn(0, "N", 5));
    }

    [Fact]
    public void Falls_back_to_invariant_culture_for_an_unknown_lcid()
    {
        ILocalPluginContext ctx = Context();
        MessageService svc = Service(ctx);
        svc.AddSource(new DictionaryMessageSource().Add(1033, "N", "Value {0}"));

        // 999999 has no template (falls back to 1033) and is not a real culture (formats invariant, no throw).
        Assert.Equal("Value 5", svc.GetMessageIn(999999, "N", 5));
    }

    // ---- Empty-key guards -------------------------------------------------------------------------

    [Fact]
    public void GetMessageIn_rejects_an_empty_key()
    {
        ILocalPluginContext ctx = Context(UserSettings(1033));
        Assert.Throws<ArgumentException>(() => Service(ctx).GetMessageIn(1033, ""));
    }

    [Fact]
    public void TryGetMessage_returns_false_for_an_empty_key()
    {
        ILocalPluginContext ctx = Context(UserSettings(1033));
        Assert.False(Service(ctx).TryGetMessage("", out string? message));
        Assert.Null(message);
    }

    // ---- Organization language fallback / labels table scope (A-73) ------------------------------------

    private static Entity Organization(int languageCode) =>
        new Entity("organization", Org) { ["languagecode"] = languageCode };

    [Fact]
    public void A_message_missing_in_the_user_language_falls_back_to_the_organization_language_before_the_default()
    {
        ILocalPluginContext ctx = Context(UserSettings(1031), Organization(1036));
        MessageService svc = Service(ctx);
        svc.AddSource(new DictionaryMessageSource().Add(1036, "K", "org").Add(1033, "K", "default"));

        Assert.Equal("org", svc.GetMessage("K"));
        Assert.True(svc.TryGetMessage("K", out string? message));
        Assert.Equal("org", message);
    }

    [Fact]
    public void The_default_language_still_applies_when_the_organization_language_has_no_template()
    {
        ILocalPluginContext ctx = Context(UserSettings(1031), Organization(1036));
        MessageService svc = Service(ctx);
        svc.AddSource(new DictionaryMessageSource().Add(1033, "K", "default"));

        Assert.Equal("default", svc.GetMessage("K"));
    }

    [Fact]
    public void A_user_without_a_language_setting_resolves_to_the_organization_language()
    {
        ILocalPluginContext ctx = Context(Organization(1036));
        MessageService svc = Service(ctx);

        Assert.Equal(1036, svc.ResolveUserLanguageCode());
        Assert.Equal(1036, svc.ResolveOrganizationLanguageCode());
        Assert.Equal(1036, Service(ctx).ResolveUserLanguageCode(TimeSpan.FromMinutes(1)));
        Assert.Equal(1036, Service(ctx).ResolveOrganizationLanguageCode(TimeSpan.FromMinutes(1)));
    }

    [Fact]
    public void Without_an_organization_row_the_chain_ends_at_the_default()
    {
        ILocalPluginContext ctx = Context();
        MessageService svc = Service(ctx);

        Assert.Equal(0, svc.ResolveOrganizationLanguageCode());
        Assert.Equal(1033, svc.ResolveUserLanguageCode());
    }

    [Fact]
    public void The_missing_message_error_names_the_organization_language()
    {
        ILocalPluginContext ctx = Context(UserSettings(1031), Organization(1036));
        MessageService svc = Service(ctx);

        InvalidPluginExecutionException ex = Assert.Throws<InvalidPluginExecutionException>(() => svc.GetMessage("NOPE"));
        Assert.Contains("organization language 1036", ex.Message);
    }

    [Fact]
    public void Labels_table_ignores_deactivated_rows()
    {
        var active = new Entity("vela_label", Guid.NewGuid()) { ["vela_key"] = "K", ["vela_lcid"] = 1033, ["vela_value"] = "active", ["statecode"] = new OptionSetValue(0) };
        var inactive = new Entity("vela_label", Guid.NewGuid()) { ["vela_key"] = "OLD", ["vela_lcid"] = 1033, ["vela_value"] = "retired", ["statecode"] = new OptionSetValue(1) };
        ILocalPluginContext ctx = Context(UserSettings(1033), active, inactive);
        MessageService svc = Service(ctx);
        svc.AddSource(new DataverseTableMessageSource(ctx, new PluginCacheService(), "vela_label", "vela_key", "vela_lcid", "vela_value"));

        Assert.Equal("active", svc.GetMessage("K"));
        Assert.False(svc.TryGetMessage("OLD", out _));
    }

    [Fact]
    public void Labels_table_cache_key_includes_the_column_mapping()
    {
        // Two sources over the same table, mapped to different value columns, share one cache: each must keep its
        // own snapshot instead of the second reading the first one's.
        var row = new Entity("vela_label", Guid.NewGuid())
        {
            ["vela_key"] = "K",
            ["vela_lcid"] = 1033,
            ["vela_value"] = "short",
            ["vela_longvalue"] = "long",
        };
        ILocalPluginContext ctx = Context(UserSettings(1033), row);
        var cache = new PluginCacheService();
        var shortSource = new DataverseTableMessageSource(ctx, cache, "vela_label", "vela_key", "vela_lcid", "vela_value", cacheFor: TimeSpan.FromMinutes(5));
        var longSource = new DataverseTableMessageSource(ctx, cache, "vela_label", "vela_key", "vela_lcid", "vela_longvalue", cacheFor: TimeSpan.FromMinutes(5));

        Assert.True(shortSource.TryGetTemplate("K", 1033, out string? shortText));
        Assert.True(longSource.TryGetTemplate("K", 1033, out string? longText));
        Assert.Equal("short", shortText);
        Assert.Equal("long", longText);
    }

    [Fact]
    public void A_template_that_does_not_match_its_arguments_names_the_key_and_language()
    {
        ILocalPluginContext ctx = Context(UserSettings(1033));
        MessageService svc = Service(ctx);
        svc.AddSource(new DictionaryMessageSource().Add(1033, "ERR_RANGE", "{0} must be below {1}."));

        InvalidPluginExecutionException ex = Assert.Throws<InvalidPluginExecutionException>(() => svc.GetMessage("ERR_RANGE", "Amount"));
        Assert.Contains("'ERR_RANGE'", ex.Message);
        Assert.Contains("1033", ex.Message);
        Assert.IsType<FormatException>(ex.InnerException);

        // Not a missing message: TryGetMessage reports the defect too instead of returning false.
        Assert.Throws<InvalidPluginExecutionException>(() => svc.TryGetMessage("ERR_RANGE", out _, "Amount"));
    }
}
