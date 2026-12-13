using System.Text.Json;
using Microsoft.Extensions.AI;
using Sanare.Core.Agents;
using Sanare.Core.Extraction;
using Sanare.Core.Scripting;
using Sanare.Core.Tests.Integration.Throttling;
using Sanare.Core.Tests.Support;
using Sanare.Sample;
using Sanare.Core.Throttling;

namespace Sanare.Core.Tests.Integration.Scripting;

/// <summary>
/// The write, reuse and repair flow with a scripted model in place of OmniRoute, on Playwright's Chromium, so it runs in CI
/// without a gateway or a CloakBrowser license.
/// </summary>
[Collection(ChromiumCollection.Name)]
public sealed class ScriptedExtractorOfflineTests : IDisposable
{
    private readonly string _scripts = Path.Combine(Path.GetTempPath(), $"sanare-offline-scripts-{Guid.NewGuid():N}");

    [Fact]
    public async Task ExtractAsync_AuthorsOnceThenRunsTheScriptWithoutAModelAndPatchesItWhenThePageChanges()
    {
        var ct = TestContext.Current.CancellationToken;
        var first = ProductFixture.Random() with { OnSale = true };
        await using var site = StaticPageServer.Start(first.Html);
        await using var chromium = await ThrottledChromium.LaunchAsync(new() { MinDelay = TimeSpan.Zero, Jitter = TimeSpan.Zero });
        var store = new ScriptStore(_scripts);
        var schema = SchemaJson.Create<Product>();
        var usage = new UsageDetails { InputTokenCount = 120, OutputTokenCount = 30 };

        var authoring = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(ProductScripts.SubmitTool, ProductScripts.Original, usage),
            ScriptedChatClient.Says("Submitted."));
        var authored = await Extractor(authoring, chromium, store).ExtractAsync<Product>(site.Url, ct);

        Assert.Equal(ExtractionSource.Authored, authored.Source);
        Assert.Equal(first.Name, authored.Data.Name);
        Assert.Equal(authored.Script.Commit, Assert.Single(store.History(site.Url, schema)).Commit);
        Assert.Equal(120, authored.Usage?.InputTokenCount);
        Assert.Equal(30, authored.Usage?.OutputTokenCount);
        Assert.Contains("$.name", authored.Quality.FilledPaths);
        Assert.Empty(authored.Quality.Issues);

        var second = ProductFixture.Random() with { OnSale = false };
        site.Html = second.Html;
        var unused = new ScriptedChatClient();
        var scripted = await Extractor(unused, chromium, store).ExtractAsync<Product>(site.Url, ct);

        Assert.Equal(ExtractionSource.StoredScript, scripted.Source);
        Assert.Equal(second.Name, scripted.Data.Name);
        Assert.Empty(unused.Calls);
        Assert.Contains("$.name", scripted.Quality.FilledPaths);

        site.Html = second.RedesignedHtml;
        var repairing = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(ProductScripts.SubmitTool, ProductScripts.Patched),
            ScriptedChatClient.Says("Patched."));
        var repaired = await Extractor(repairing, chromium, store).ExtractAsync<Product>(site.Url, ct);

        Assert.Equal(ExtractionSource.Repaired, repaired.Source);
        Assert.Equal(ScriptFailure.NoData, repaired.Breakage?.Failure);
        Assert.Equal(second.Name, repaired.Data.Name);
        Assert.Equal(second.Price, repaired.Data.Price);
        Assert.Contains("$.price", repaired.Quality.FilledPaths);
        Assert.Equal(2, store.History(site.Url, schema).Count);
        var prompt = string.Concat(repairing.Calls[0].Where(message => message.Role == ChatRole.User).Select(message => message.Text));
        Assert.Contains("#product-name", prompt, StringComparison.Ordinal);
        Assert.Contains("Patch it", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExtractAsync_LinksTheCommitToATranscriptHoldingTheDraftsTheAcceptedScriptAndTheUsage()
    {
        var ct = TestContext.Current.CancellationToken;
        var fixture = ProductFixture.Random();
        await using var site = StaticPageServer.Start(fixture.Html);
        await using var chromium = await ThrottledChromium.LaunchAsync(new() { MinDelay = TimeSpan.Zero, Jitter = TimeSpan.Zero });
        var store = new ScriptStore(Path.Combine(_scripts, "scripts"));
        var usage = new UsageDetails { InputTokenCount = 120, OutputTokenCount = 30, TotalTokenCount = 150 };
        var model = new ScriptedChatClient(
            ScriptedChatClient.CallsTool("run_script", ProductScripts.Patched),
            ScriptedChatClient.CallsTool(ProductScripts.SubmitTool, ProductScripts.Original, usage),
            ScriptedChatClient.Says("Submitted."));

        var authored = await Extractor(model, chromium, store).ExtractAsync<Product>(site.Url, ct);

        var sessionId = Assert.IsType<string>(authored.SessionId);
        Assert.Equal(sessionId, Assert.Single(store.History(site.Url, SchemaJson.Create<Product>())).SessionId);
        var transcript = File.ReadAllLines(Path.Combine(store.DefaultSessionDirectory, sessionId + ".jsonl"))
            .Select(line => JsonDocument.Parse(line).RootElement)
            .ToList();
        Assert.Equal("session", transcript[0].GetProperty("type").GetString());
        Assert.Equal("prompt", transcript[1].GetProperty("type").GetString());
        var drafts = transcript.Where(line => line.GetProperty("type").GetString() == "draft").ToList();
        Assert.Equal([ProductScripts.Patched, ProductScripts.Original], drafts.Select(draft => draft.GetProperty("script").GetString()));
        Assert.Equal("accepted", drafts[^1].GetProperty("outcome").GetString());
        Assert.Equal(150, transcript.Single(line => line.GetProperty("type").GetString() == "usage").GetProperty("totalTokens").GetInt64());
        Assert.Equal("accepted", transcript[^1].GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task ExtractAsync_WithOnlySoftViolations_KeepsTheStoredScriptAndRecordsTheIssues()
    {
        var ct = TestContext.Current.CancellationToken;
        var fixture = ProductFixture.Random();
        await using var site = StaticPageServer.Start(fixture.Html);
        await using var chromium = await ThrottledChromium.LaunchAsync(new() { MinDelay = TimeSpan.Zero, Jitter = TimeSpan.Zero });
        var store = new ScriptStore(_scripts);
        var schema = SchemaJson.Parse("""
            {"type":"object","required":["name"],"properties":{"name":{"type":["string","null"]},
              "sku":{"type":["string","null"],"pattern":"^\\d+$"},"price":{"type":["number","null"],"minimum":100000}}}
            """);
        var authoring = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(ProductScripts.SubmitTool, ProductScripts.Original),
            ScriptedChatClient.Says("Submitted."));

        var authored = await Extractor(authoring, chromium, store).ExtractAsync(site.Url, schema, ct);

        Assert.Equal(ExtractionSource.Authored, authored.Source);
        Assert.Equal(fixture.Name, authored.Data.GetProperty("name").GetString());
        Assert.Equal(["sku", "price"], authored.Quality.Issues.Select(issue => issue.Path[2..]));

        var unused = new ScriptedChatClient();
        var stored = await Extractor(unused, chromium, store).ExtractAsync(site.Url, schema, ct);

        Assert.Equal(ExtractionSource.StoredScript, stored.Source);
        Assert.Null(stored.Breakage);
        Assert.Empty(unused.Calls);
        Assert.Equal([("$.sku", "pattern"), ("$.price", "minimum")], stored.Quality.Issues.Select(issue => (issue.Path, issue.Keyword)));
        Assert.Single(store.History(site.Url, schema));
    }

    [Fact]
    public async Task ExtractAsync_WhenTheRewriteBudgetIsSpent_ReportsTheBrokenScriptWithoutCallingTheModel()
    {
        var ct = TestContext.Current.CancellationToken;
        var fixture = ProductFixture.Random();
        await using var site = StaticPageServer.Start(fixture.RedesignedHtml);
        await using var chromium = await ThrottledChromium.LaunchAsync(new() { MinDelay = TimeSpan.Zero, Jitter = TimeSpan.Zero });
        var store = new ScriptStore(_scripts);
        var schema = SchemaJson.Create<Product>();
        store.Save(site.Url, schema, "return \"{}\";");
        store.Save(site.Url, schema, ProductScripts.Original);
        var model = new ScriptedChatClient();
        var extractor = Extractor(model, chromium, store);
        extractor.RepairPolicy.MaxRewrites = 1;

        var thrown = await Assert.ThrowsAsync<ScriptBrokenException>(() => extractor.ExtractAsync<Product>(site.Url, ct));

        Assert.Equal(ScriptFailure.NoData, thrown.Failure);
        Assert.Empty(model.Calls);
        Assert.Equal(2, store.History(site.Url, schema).Count);
    }

    [Fact]
    public async Task ExtractAsync_WhenTheModelOnlySubmitsAForbiddenScript_FailsAuthoringAndStoresNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var site = StaticPageServer.Start(ProductFixture.Random().Html);
        await using var chromium = await ThrottledChromium.LaunchAsync(new() { MinDelay = TimeSpan.Zero, Jitter = TimeSpan.Zero });
        var store = new ScriptStore(_scripts);
        var model = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(ProductScripts.SubmitTool, """return System.IO.File.ReadAllText("secret.txt");"""),
            ScriptedChatClient.Says("I could not."));

        var exception = await Assert.ThrowsAsync<ScriptAuthoringException>(() => Extractor(model, chromium, store).ExtractAsync<Product>(site.Url, ct));

        Assert.StartsWith($"rejected ({ScriptFailure.Compilation})", exception.LastRejection, StringComparison.Ordinal);
        Assert.Null(store.Find(site.Url, SchemaJson.Create<Product>()));
    }

    private const string SubmitTool = ProductScripts.SubmitTool;

    private const string ScriptHeader = """
        await Page.GotoAsync(Url);
        async Task<string?> Text(string selector) =>
            await Page.Locator(selector).CountAsync() == 0 ? null : (await Page.Locator(selector).First.InnerTextAsync()).Trim();
        """;

    private const string StaleNameScript = ScriptHeader + """

        return JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["name"] = await Text("#product-name"),
            ["sku"] = await Text("[data-field=article]"),
        });
        """;

    private const string FixedNameScript = ScriptHeader + """

        return JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["name"] = await Text(".product-title"),
            ["sku"] = await Text("[data-field=article]"),
        });
        """;

    private static readonly JsonElement NamedSchema = SchemaJson.Parse("""
        {"type":"object","required":["name"],"properties":{"name":{"type":["string","null"]},"sku":{"type":["string","null"]},
          "nextPage":{"type":["string","null"]}}}
        """);

    [Fact]
    public async Task ExtractAsync_RepairsAStoredScriptWhoseRequiredFieldComesBackEmptyAndRejectsADraftThatLeavesItEmpty()
    {
        var ct = TestContext.Current.CancellationToken;
        var fixture = ProductFixture.Random();
        await using var site = StaticPageServer.Start(fixture.RedesignedHtml);
        await using var chromium = await ThrottledChromium.LaunchAsync(new() { MinDelay = TimeSpan.Zero, Jitter = TimeSpan.Zero });
        var store = new ScriptStore(_scripts);
        store.Save(site.Url, NamedSchema, StaleNameScript);
        var model = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(SubmitTool, StaleNameScript),
            ScriptedChatClient.CallsTool(SubmitTool, FixedNameScript),
            ScriptedChatClient.Says("Fixed."));
        var extractor = Extractor(model, chromium, store);
        extractor.RepairPolicy.MaxRewrites = 1;

        var repaired = await extractor.ExtractAsync(site.Url, NamedSchema, ct);

        Assert.Equal(ExtractionSource.Repaired, repaired.Source);
        Assert.Equal(ScriptFailure.RequiredFieldEmpty, repaired.Breakage?.Failure);
        Assert.Contains("$.name", repaired.Breakage?.Message, StringComparison.Ordinal);
        Assert.Equal(fixture.Name, repaired.Data.GetProperty("name").GetString());
        var rejection = model.Calls[1].SelectMany(message => message.Contents).OfType<FunctionResultContent>().Single();
        Assert.StartsWith($"rejected ({ScriptFailure.RequiredFieldEmpty})", rejection.Result?.ToString(), StringComparison.Ordinal);
        Assert.Equal(2, store.History(site.Url, NamedSchema).Count);
    }

    [Fact]
    public async Task ExtractPagesAsync_ExtractsALastPageWithoutANextLinkWithoutAnyExemption()
    {
        var ct = TestContext.Current.CancellationToken;
        var fixture = ProductFixture.Random();
        await using var site = StaticPageServer.Start(fixture.RedesignedHtml);
        await using var chromium = await ThrottledChromium.LaunchAsync(new() { MinDelay = TimeSpan.Zero, Jitter = TimeSpan.Zero });
        var store = new ScriptStore(_scripts);
        var schema = SchemaJson.Parse("""{"type":"object","required":["name"],"properties":{"name":{"type":["string","null"]},"nextPage":{"type":["string","null"]}}}""");
        var script = ScriptHeader + """

            return JsonSerializer.Serialize(new Dictionary<string, object?> { ["name"] = await Text(".product-title"), ["nextPage"] = null });
            """;
        var model = new ScriptedChatClient(ScriptedChatClient.CallsTool(SubmitTool, script), ScriptedChatClient.Says("Submitted."));
        var extractor = Extractor(model, chromium, store);

        var authored = await extractor.ExtractPagesAsync(site.Url, schema, _ => null, template: "listing", cancellationToken: ct).ToListAsync(ct);
        var stored = await extractor.ExtractPagesAsync(site.Url, schema, _ => null, template: "listing", cancellationToken: ct).ToListAsync(ct);

        Assert.Equal(ExtractionSource.Authored, Assert.Single(authored).Source);
        Assert.Equal(ExtractionSource.StoredScript, Assert.Single(stored).Source);
        Assert.Equal(fixture.Name, stored[0].Data.GetProperty("name").GetString());
    }

    [Fact]
    public async Task ExtractAsync_WhenAStoredScriptMeetsAChallengePageServedWith200_ThrowsThrottledPausesTheHostAndDoesNotRepair()
    {
        var ct = TestContext.Current.CancellationToken;
        var fixture = ProductFixture.Random();
        await using var site = StaticPageServer.Start(fixture.Html);
        await using var chromium = await ThrottledChromium.LaunchAsync(new() { MinDelay = TimeSpan.Zero, Jitter = TimeSpan.Zero });
        var store = new ScriptStore(_scripts);
        var authoring = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(ProductScripts.SubmitTool, ProductScripts.Original),
            ScriptedChatClient.Says("Submitted."));
        await Extractor(authoring, chromium, store).ExtractAsync<Product>(site.Url, ct);

        site.Html = "<!doctype html><html><head><title>Just a moment...</title></head><body>Please verify you are a human.</body></html>";
        var unused = new ScriptedChatClient();
        var limiter = chromium.Throttle.Limiter;
        var before = limiter.GetStatistics(site.Url);

        var broken = await Assert.ThrowsAsync<ScriptBrokenException>(
            () => Extractor(unused, chromium, store, new TextChallengeDetector()).ExtractAsync<Product>(site.Url, ct));

        Assert.Equal(ScriptFailure.Throttled, broken.Failure);
        Assert.Empty(unused.Calls);
        Assert.Single(store.History(site.Url, SchemaJson.Create<Product>()));
        var after = limiter.GetStatistics(site.Url);
        Assert.Equal(1, after.Challenges);
        Assert.Equal(before.Requests + 1, after.Requests);
        Assert.True(limiter.Cooldown(site.Url) > TimeSpan.Zero);
    }

    [Fact]
    public async Task ExtractAsync_WhenTheRetryOfAFailedRunIsThrottled_ThrowsThrottledWithoutRepairing()
    {
        var ct = TestContext.Current.CancellationToken;
        const string script = """
            await Page.GotoAsync(Url);
            var title = await Page.TitleAsync();
            if (title.StartsWith("404")) throw new InvalidOperationException("selector gone");
            return JsonSerializer.Serialize(new Dictionary<string, object?> { ["title"] = title });
            """;
        var schema = SchemaJson.Parse("""{"type":"object","properties":{"title":{"type":["string","null"]}}}""");
        await using var site = ScriptedSite.Start();
        site.Then(200).Then(404).Then(429);
        await using var chromium = await ThrottledChromium.LaunchAsync(new() { MinDelay = TimeSpan.Zero, Jitter = TimeSpan.Zero });
        var store = new ScriptStore(_scripts);
        var authoring = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(ProductScripts.SubmitTool, script),
            ScriptedChatClient.Says("Submitted."));
        var url = site.Page("item");
        await Extractor(authoring, chromium, store).ExtractAsync(url, schema, cancellationToken: ct);

        var unused = new ScriptedChatClient();
        var broken = await Assert.ThrowsAsync<ScriptBrokenException>(() => Extractor(unused, chromium, store).ExtractAsync(url, schema, cancellationToken: ct));

        Assert.Equal(ScriptFailure.Throttled, broken.Failure);
        Assert.Empty(unused.Calls);
        Assert.Single(store.History(url, schema));
    }

    [Fact]
    public async Task ExtractAsync_WhenAuthoringMeetsAThrottledPage_TellsTheModelItIsNotAScriptFaultAndThrowsThrottled()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var site = ScriptedSite.Start();
        site.Then(429);
        await using var chromium = await ThrottledChromium.LaunchAsync(new() { MinDelay = TimeSpan.Zero, Jitter = TimeSpan.Zero });
        var model = new ScriptedChatClient(
            ScriptedChatClient.CallsTool("run_script", ProductScripts.Original),
            ScriptedChatClient.Says("The site is blocking me."));

        var broken = await Assert.ThrowsAsync<ScriptBrokenException>(
            () => Extractor(model, chromium, new ScriptStore(_scripts)).ExtractAsync<Product>(site.Page("item"), ct));

        Assert.Equal(ScriptFailure.Throttled, broken.Failure);
        var result = model.Calls[1].SelectMany(message => message.Contents).OfType<FunctionResultContent>().Single().Result?.ToString();
        Assert.StartsWith($"blocked ({ScriptFailure.Throttled})", result, StringComparison.Ordinal);
        Assert.Contains("not a problem with the script", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExtractAsync_WithoutADetector_StillTreatsAChallengePageAsAChangedPage()
    {
        var ct = TestContext.Current.CancellationToken;
        var fixture = ProductFixture.Random();
        await using var site = StaticPageServer.Start(fixture.Html);
        await using var chromium = await ThrottledChromium.LaunchAsync(new() { MinDelay = TimeSpan.Zero, Jitter = TimeSpan.Zero });
        var store = new ScriptStore(_scripts);
        var authoring = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(ProductScripts.SubmitTool, ProductScripts.Original),
            ScriptedChatClient.Says("Submitted."));
        await Extractor(authoring, chromium, store).ExtractAsync<Product>(site.Url, ct);
        site.Html = "<!doctype html><html><head><title>Just a moment...</title></head><body>Please verify you are a human.</body></html>";

        var repairing = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(ProductScripts.SubmitTool, ProductScripts.Original),
            ScriptedChatClient.Says("The page no longer has the product."));
        var failed = await Assert.ThrowsAsync<ScriptAuthoringException>(
            () => Extractor(repairing, chromium, store).ExtractAsync<Product>(site.Url, ct));

        Assert.NotEmpty(repairing.Calls);
        Assert.NotNull(failed.LastRejection);
        Assert.DoesNotContain(ScriptFailure.Throttled.ToString(), failed.LastRejection, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExtractAsync_WithInputs_AuthorsOnceAndReusesTheScriptForOtherValuesOfTheSameShape()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var site = StaticPageServer.Start(ConfiguratorPage.Html);
        await using var chromium = await ThrottledChromium.LaunchAsync(new() { MinDelay = TimeSpan.Zero, Jitter = TimeSpan.Zero });
        var store = new ScriptStore(_scripts);
        var schema = SchemaJson.Parse(ConfiguratorScripts.Schema);
        var authoring = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(ConfiguratorScripts.SubmitTool, ConfiguratorScripts.PriceForSize),
            ScriptedChatClient.Says("Submitted."));

        var small = await Extractor(authoring, chromium, store).ExtractAsync(site.Url, schema, ScriptInputs.From(new { size = "S" }), null, ct);

        Assert.Equal(ExtractionSource.Authored, small.Source);
        Assert.Equal("€ 19.00", small.Data.GetProperty("price").GetString());
        Assert.Equal("S", small.Inputs?.Values.GetProperty("size").GetString());

        var unused = new ScriptedChatClient();
        var large = await Extractor(unused, chromium, store).ExtractAsync(site.Url, schema, ScriptInputs.From(new { size = "L" }), null, ct);

        Assert.Equal(ExtractionSource.StoredScript, large.Source);
        Assert.Equal("€ 39.00", large.Data.GetProperty("price").GetString());
        Assert.Equal("L", large.Inputs?.Values.GetProperty("size").GetString());
        Assert.Empty(unused.Calls);
        Assert.Equal(2, authoring.Calls.Count);
        Assert.Single(store.List());
        Assert.Equal(small.Script.Path, large.Script.Path);
    }

    [Fact]
    public async Task ExtractAsync_WithADifferentInputShape_AuthorsASecondScriptAndKeepsTheFirst()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var site = StaticPageServer.Start(ConfiguratorPage.Html);
        await using var chromium = await ThrottledChromium.LaunchAsync(new() { MinDelay = TimeSpan.Zero, Jitter = TimeSpan.Zero });
        var store = new ScriptStore(_scripts);
        var schema = SchemaJson.Parse(ConfiguratorScripts.Schema);
        await Extractor(
            new ScriptedChatClient(ScriptedChatClient.CallsTool(ConfiguratorScripts.SubmitTool, ConfiguratorScripts.PriceForSize), ScriptedChatClient.Says("Done.")),
            chromium,
            store).ExtractAsync(site.Url, schema, ScriptInputs.From(new { size = "S" }), null, ct);

        var second = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(
                ConfiguratorScripts.SubmitTool,
                ConfiguratorScripts.PriceForSize.Replace("Inputs.GetProperty(\"size\").GetString()!", "Inputs.GetProperty(\"model\").GetString()!", StringComparison.Ordinal)),
            ScriptedChatClient.Says("Done."));
        var other = await Extractor(second, chromium, store).ExtractAsync(site.Url, schema, ScriptInputs.From(new { model = "M" }), null, ct);

        Assert.Equal(ExtractionSource.Authored, other.Source);
        Assert.Equal(2, store.List().Count);
        Assert.Equal(ExtractionSource.StoredScript, (await Extractor(new ScriptedChatClient(), chromium, store).ExtractAsync(site.Url, schema, ScriptInputs.From(new { size = "L" }), null, ct)).Source);
    }

    [Fact]
    public async Task ExtractAsync_WithoutInputs_DoesNotReuseAScriptStoredForInputs()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var site = StaticPageServer.Start(ConfiguratorPage.Html);
        await using var chromium = await ThrottledChromium.LaunchAsync(new() { MinDelay = TimeSpan.Zero, Jitter = TimeSpan.Zero });
        var store = new ScriptStore(_scripts);
        var schema = SchemaJson.Parse(ConfiguratorScripts.Schema);
        await Extractor(
            new ScriptedChatClient(ScriptedChatClient.CallsTool(ConfiguratorScripts.SubmitTool, ConfiguratorScripts.PriceForSize), ScriptedChatClient.Says("Done.")),
            chromium,
            store).ExtractAsync(site.Url, schema, ScriptInputs.From(new { size = "S" }), null, ct);

        Assert.Null(store.Find(site.Url, schema));
        Assert.NotNull(store.Find(site.Url, schema, ScriptInputs.From(new { size = "L" }), null));
    }

    [Theory]
    [InlineData(ConfiguratorScripts.IgnoresInputs, "never reads Inputs")]
    [InlineData(ConfiguratorScripts.TouchesInputsButReturnsConstantData, "same data")]
    public async Task ExtractAsync_WithInputs_RejectsAScriptThatDoesNotFollowThem(string script, string rejection)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var site = StaticPageServer.Start(ConfiguratorPage.Html);
        await using var chromium = await ThrottledChromium.LaunchAsync(new() { MinDelay = TimeSpan.Zero, Jitter = TimeSpan.Zero });
        var store = new ScriptStore(_scripts);
        var inputs = new ScriptInputs(
            SchemaJson.Parse("""{"size":"S"}"""),
            SchemaJson.Parse("""{"type":"object","properties":{"size":{"enum":["S","M","L"]}},"required":["size"]}"""));
        var model = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(ConfiguratorScripts.SubmitTool, script),
            ScriptedChatClient.Says("Giving up."));

        var failed = await Assert.ThrowsAsync<ScriptAuthoringException>(
            () => Extractor(model, chromium, store).ExtractAsync(site.Url, SchemaJson.Parse(ConfiguratorScripts.Schema), inputs, null, ct));

        Assert.Contains(rejection, failed.LastRejection, StringComparison.Ordinal);
        Assert.Empty(store.List());
    }

    [Fact]
    public async Task ExtractAsync_WithAnOversizedFile_ThrowsBeforeTheModelOrTheStoreIsTouched()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var site = StaticPageServer.Start(ConfiguratorPage.Html);
        await using var chromium = await ThrottledChromium.LaunchAsync(new() { MinDelay = TimeSpan.Zero, Jitter = TimeSpan.Zero });
        var store = new ScriptStore(_scripts);
        var model = new ScriptedChatClient();
        var inputs = new ScriptInputs(ScriptInputs.None.Values) { Files = { ["drawing"] = new ScriptFile("big.bin", "application/octet-stream", new byte[ScriptInputs.MaxFileBytes + 1]) } };

        await Assert.ThrowsAsync<ScriptInputException>(
            () => Extractor(model, chromium, store).ExtractAsync(site.Url, SchemaJson.Parse(ConfiguratorScripts.Schema), inputs, null, ct));

        Assert.Empty(model.Calls);
        Assert.False(Directory.Exists(_scripts));
    }

    [Fact]
    public async Task ExtractAsync_WithInputs_RecordsTheValueKindsAndFileDigestsButNeverTheBytesInTheTranscript()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var site = StaticPageServer.Start(ConfiguratorPage.Html);
        await using var chromium = await ThrottledChromium.LaunchAsync(new() { MinDelay = TimeSpan.Zero, Jitter = TimeSpan.Zero });
        var store = new ScriptStore(Path.Combine(_scripts, "scripts"));
        var content = System.Text.Encoding.UTF8.GetBytes("top secret drawing");
        var inputs = new ScriptInputs(SchemaJson.Parse("""{"size":"S"}"""), SchemaJson.Parse("""{"type":"object","properties":{"size":{"enum":["S","M","L"]}},"required":["size"]}"""))
        {
            Files = { ["drawing"] = new ScriptFile("part.txt", "text/plain", content) },
        };
        var script = ConfiguratorScripts.PriceForSize.Replace("await Page.GotoAsync(Url);", "await Page.GotoAsync(Url);\nvar attached = Files.Names.Count;", StringComparison.Ordinal);
        var model = new ScriptedChatClient(ScriptedChatClient.CallsTool(ConfiguratorScripts.SubmitTool, script), ScriptedChatClient.Says("Done."));

        var authored = await Extractor(model, chromium, store).ExtractAsync(site.Url, SchemaJson.Parse(ConfiguratorScripts.Schema), inputs, null, ct);

        var text = File.ReadAllText(Path.Combine(store.DefaultSessionDirectory, authored.SessionId + ".jsonl"));
        var start = JsonDocument.Parse(text.Split('\n')[0]).RootElement.GetProperty("inputs");
        Assert.Equal("String", start.GetProperty("values").GetProperty("size").GetString());
        var file = Assert.Single(start.GetProperty("files").EnumerateArray());
        Assert.Equal("drawing", file.GetProperty("name").GetString());
        Assert.Equal(content.Length, file.GetProperty("bytes").GetInt32());
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(content)), file.GetProperty("sha256").GetString());
        Assert.DoesNotContain("top secret drawing", text, StringComparison.Ordinal);
        Assert.DoesNotContain(Convert.ToBase64String(content), text, StringComparison.Ordinal);
    }

    private static ScriptedExtractor Extractor(ScriptedChatClient model, ThrottledChromium chromium, ScriptStore store, IChallengeDetector? detector = null)
    {
        var runner = new PlaywrightScriptRunner(chromium.Session, detector, chromium.Throttle.Limiter);
        return new ScriptedExtractor(new ExtractionScriptAuthor(new ChatClientAgentFactory(model), chromium.Session, runner), runner, store);
    }

    public void Dispose()
    {
        if (Directory.Exists(_scripts))
        {
            // Git marks object files read-only, which Directory.Delete refuses on Windows.
            foreach (var file in Directory.EnumerateFiles(_scripts, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_scripts, recursive: true);
        }
    }
}
