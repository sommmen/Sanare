using System.Diagnostics;
using System.Text.Json;
using LibGit2Sharp;
using Microsoft.Extensions.Time.Testing;
using Sanare.Core.Agents;
using Sanare.Core.Browser;
using Sanare.Core.Extraction;
using Sanare.Core.Scripting;
using Sanare.Core.Tests.Support;

namespace Sanare.Core.Tests.Unit.Scripting;

public sealed class ScriptStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"sanare-store-{Guid.NewGuid():N}");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
    private readonly ScriptStore _store;
    private readonly Uri _url = new("https://shop.example/products/widget?id=1");

    public ScriptStoreTests() => _store = new ScriptStore(_directory, timeProvider: _time);

    // ReSharper disable once NotAccessedPositionalProperty.Local - read reflectively by SchemaJson
    private sealed record Product(string? Name);

    // ReSharper disable once NotAccessedPositionalProperty.Local - read reflectively by SchemaJson
    private sealed record Other(string? Title);

    [Fact]
    public void Find_ReturnsNullWhileTheRepositoryIsEmptyOrMissing()
    {
        Assert.Null(_store.Find(_url, SchemaJson.Create<Product>()));
        Assert.False(Directory.Exists(_directory));
    }

    [Fact]
    public void Save_CreatesTheRepositoryAndCommitsTheScriptWithItsMetadata()
    {
        var schema = SchemaJson.Create<Product>();

        var saved = _store.Save(_url, schema, "return \"{}\";");

        Assert.True(Repository.IsValid(_directory));
        using var repository = new Repository(_directory);
        var commit = Assert.Single(repository.Commits);
        Assert.Equal(saved.Commit, commit.Sha);
        Assert.Equal($"Add script for {_url}", commit.MessageShort);
        Assert.Equal("Sanare", commit.Author.Name);
        Assert.Equal(
            [Path.GetFileName(saved.Path), Path.ChangeExtension(Path.GetFileName(saved.Path), ".json")],
            commit.Tree.Select(entry => entry.Name).Order(StringComparer.Ordinal));
        Assert.True(repository.RetrieveStatus().IsDirty is false);
    }

    [Fact]
    public void Find_ReturnsTheCommittedScriptAsAReadableCsxFile()
    {
        var schema = SchemaJson.Create<Product>();
        var saved = _store.Save(_url, schema, "return \"{}\";");

        var found = _store.Find(_url, schema);

        Assert.NotNull(found);
        Assert.Equal("return \"{}\";", found.Script);
        Assert.Equal(saved.Path, found.Path);
        Assert.Equal(saved.Commit, found.Commit);
        Assert.EndsWith(".csx", found.Path, StringComparison.Ordinal);
        Assert.StartsWith("shop-example-products-widget-", Path.GetFileName(found.Path), StringComparison.Ordinal);
    }

    [Fact]
    public void Find_StillLoadsMetadataThatRecordedExpectedFields()
    {
        var schema = SchemaJson.Create<Product>();
        var saved = _store.Save(_url, schema, "return \"{}\";");
        var metadataPath = Path.ChangeExtension(saved.Path, ".json");
        var legacy = File.ReadAllText(metadataPath).Replace("\"authoredAt\"", "\"expectedFields\": [\"$.name\"],\n  \"authoredAt\"", StringComparison.Ordinal);
        File.WriteAllText(metadataPath, legacy);
        using (var repository = new Repository(_directory))
        {
            Commands.Stage(repository, metadataPath);
            var signature = new Signature("Sanare", "sanare@localhost", _time.GetUtcNow());
            repository.Commit("Legacy metadata", signature, signature);
        }

        var found = _store.Find(_url, schema);

        Assert.NotNull(found);
        Assert.Equal("return \"{}\";", found.Script);
    }
    [Fact]
    public void Find_ReadsTheLatestCommitNotUncommittedEditsInTheWorkingTree()
    {
        var schema = SchemaJson.Create<Product>();
        var saved = _store.Save(_url, schema, "return \"committed\";");

        File.WriteAllText(saved.Path, "return \"tampered\";");

        Assert.Equal("return \"committed\";", _store.Find(_url, schema)?.Script);
    }

    [Fact]
    public void CountRewrites_CountsOnlyRewritesInsideTheWindow()
    {
        var schema = SchemaJson.Create<Product>();
        _store.Save(_url, schema, "return \"v1\";");
        _store.Save(_url, schema, "return \"v2\";");
        _time.Advance(TimeSpan.FromHours(3));
        _store.Save(_url, schema, "return \"v3\";");

        Assert.Equal(2, _store.CountRewrites(_url, schema, _time.GetUtcNow() - TimeSpan.FromDays(1)));
        Assert.Equal(1, _store.CountRewrites(_url, schema, _time.GetUtcNow() - TimeSpan.FromHours(1)));
        Assert.Equal(0, _store.CountRewrites(new Uri("https://shop.example/other"), schema, _time.GetUtcNow() - TimeSpan.FromDays(1)));
    }

    [Fact]
    public void Save_AgainCommitsARewriteWithTheReasonAndKeepsTheHistory()
    {
        var schema = SchemaJson.Create<Product>();
        var first = _store.Save(_url, schema, "return \"v1\";");

        var second = _store.Save(_url, schema, "return \"v2\";", reason: "The previous script broke: NoData");

        Assert.NotEqual(first.Commit, second.Commit);
        Assert.Equal("return \"v2\";", _store.Find(_url, schema)?.Script);
        var history = _store.History(_url, schema);
        Assert.Equal([second.Commit, first.Commit], history.Select(revision => revision.Commit));
        Assert.StartsWith($"Rewrite script for {_url}", history[0].Message, StringComparison.Ordinal);
        Assert.Contains("The previous script broke: NoData", history[0].Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Scripts_AreKeptPerUrlAndPerSchemaInOneRepository()
    {
        var schema = SchemaJson.Create<Product>();
        var otherUrl = new Uri("https://shop.example/products/widget?id=2");
        _store.Save(_url, schema, "return \"product\";");
        _store.Save(otherUrl, schema, "return \"other product\";");

        Assert.Null(_store.Find(_url, SchemaJson.Create<Other>()));
        Assert.Equal("return \"other product\";", _store.Find(otherUrl, schema)?.Script);
        Assert.Single(_store.History(_url, schema));
        using var repository = new Repository(_directory);
        Assert.Equal(2, repository.Commits.Count());
    }

    [Fact]
    public void Delete_CommitsTheRemoval()
    {
        var schema = SchemaJson.Create<Product>();
        _store.Save(_url, schema, "return \"{}\";");

        _store.Delete(_url, schema);

        Assert.Null(_store.Find(_url, schema));
        Assert.StartsWith("Remove script for", _store.History(_url, schema)[0].Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Delete_OfAMissingScriptCommitsNothing()
    {
        var schema = SchemaJson.Create<Product>();
        _store.Save(_url, schema, "return \"{}\";");

        _store.Delete(new Uri("https://shop.example/none"), schema);

        using var repository = new Repository(_directory);
        Assert.Single(repository.Commits);
    }

    [Fact]
    public void Find_ReturnsTheScriptOfATemplateForAnyPageThatMatchesIt()
    {
        var schema = SchemaJson.Create<Product>();
        const string template = "shop.example/products/**";
        var saved = _store.Save(_url, schema, "return \"template\";", template: template);

        var secondPage = _store.Find(new Uri("https://shop.example/products/gadget/blue"), schema, template);

        Assert.Equal(saved.Commit, secondPage?.Commit);
        Assert.Null(_store.Find(new Uri("https://shop.example/products/gadget"), schema));
        Assert.Null(_store.Find(new Uri("https://shop.example/products/gadget"), SchemaJson.Create<Other>(), template));
        Assert.StartsWith("shop-example-products-", Path.GetFileName(saved.Path), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://shop.example/products/*", "https://shop.example/products/widget", true)]
    [InlineData("https://shop.example/products/*", "https://shop.example/products/widget/blue", false)]
    [InlineData("shop.example/products/**", "http://shop.example:8080/products?x=1#top", true)]
    [InlineData("shop.example/products/**", "https://shop.example/other/widget", false)]
    [InlineData("*.example/p/**", "https://shop.example/p/a/b", true)]
    [InlineData("*.example/p/**", "https://shop.other/p/a", false)]
    public void TemplatePatterns_MatchOnHostAndPathOnly(string pattern, string url, bool matches)
    {
        Assert.Equal(matches, ScriptTemplate.Matches(pattern.Replace("https://", "", StringComparison.Ordinal), new Uri(url)));
    }

    [Fact]
    public void Find_RefusesATemplatePatternThatDoesNotMatchThePage()
    {
        var schema = SchemaJson.Create<Product>();

        Assert.Throws<ArgumentException>(() => _store.Find(_url, schema, "other.example/**"));
        Assert.Throws<ArgumentException>(() => _store.Save(_url, schema, "return \"x\";", template: "other.example/**"));
    }

    [Fact]
    public void ACallerKeyIsAnyTextAndNeedsNoMatchingUrl()
    {
        var schema = SchemaJson.Create<Product>();
        _store.Save(_url, schema, "return \"keyed\";", template: "shop-product");

        Assert.Equal("return \"keyed\";", _store.Find(new Uri("https://elsewhere.example/a"), schema, "shop-product")?.Script);
        Assert.Null(_store.Find(new Uri("https://elsewhere.example/a"), schema, "other-key"));
    }

    [Fact]
    public void Save_RecordsTheAuthoringPageAsVerifiedInTheCommitMessage()
    {
        var saved = _store.Save(_url, SchemaJson.Create<Product>(), "return \"{}\";", template: "shop.example/products/**");

        Assert.Equal([_url.AbsoluteUri], saved.VerifiedUrls);
        Assert.Contains($"Verified on {_url}", _store.History(_url, SchemaJson.Create<Product>(), "shop.example/products/**")[0].Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RecordVerification_CommitsOnceForEachNewPage()
    {
        var schema = SchemaJson.Create<Product>();
        const string template = "shop.example/products/**";
        var saved = _store.Save(_url, schema, "return \"{}\";", template: template);
        var second = new Uri("https://shop.example/products/gadget");

        Assert.True(_store.RecordVerification(second, schema, template));
        Assert.False(_store.RecordVerification(second, schema, template));

        var found = _store.Find(second, schema, template);
        Assert.Equal([_url.AbsoluteUri, second.AbsoluteUri], found?.VerifiedUrls);
        Assert.Equal(saved.Commit, found?.Commit);
        var history = _store.History(second, schema, template);
        Assert.Equal(2, history.Count);
        Assert.StartsWith($"Verify script on {second}", history[0].Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RecordVerification_RefreshesAKnownPageOnlyOncePerDay()
    {
        var schema = SchemaJson.Create<Product>();
        _store.Save(_url, schema, "return \"{}\";");

        _time.Advance(TimeSpan.FromHours(2));
        Assert.False(_store.RecordVerification(_url, schema));

        _time.Advance(TimeSpan.FromDays(1));
        Assert.True(_store.RecordVerification(_url, schema));
        Assert.Equal(_time.GetUtcNow(), _store.Find(_url, schema)?.VerifiedAt);
    }

    [Fact]
    public void RecordVerification_KeepsOnlyTheNewestTwentyPages()
    {
        var schema = SchemaJson.Create<Product>();
        const string template = "shop.example/**";
        _store.Save(_url, schema, "return \"{}\";", template: template);

        for (var page = 0; page < 25; page++)
        {
            _store.RecordVerification(new Uri($"https://shop.example/p/{page}"), schema, template);
        }

        var urls = _store.Find(_url, schema, template)!.VerifiedUrls;
        Assert.Equal(20, urls.Count);
        Assert.Equal("https://shop.example/p/24", urls[^1]);
    }

    [Fact]
    public void RecordVerification_OfAMissingScriptCommitsNothing()
    {
        Assert.False(_store.RecordVerification(_url, SchemaJson.Create<Product>()));
        Assert.False(Directory.Exists(_directory));
    }

    [Fact]
    public void Prune_RemovesScriptsNotVerifiedWithinTheGivenTimeInOneCommit()
    {
        var schema = SchemaJson.Create<Product>();
        var oldUrl = new Uri("https://shop.example/old");
        var oldTemplateUrl = new Uri("https://shop.example/gone/1");
        _store.Save(oldUrl, schema, "return \"old\";");
        _store.Save(oldTemplateUrl, schema, "return \"gone\";", template: "shop.example/gone/**");
        _time.Advance(TimeSpan.FromDays(40));
        _store.Save(_url, schema, "return \"fresh\";");
        var workingOld = new Uri("https://shop.example/working");
        _store.Save(workingOld, schema, "return \"working\";");
        _time.Advance(TimeSpan.FromDays(40));
        _store.RecordVerification(workingOld, schema);

        var removed = _store.Prune(TimeSpan.FromDays(60));

        Assert.Equal(2, removed);
        Assert.Null(_store.Find(oldUrl, schema));
        Assert.Null(_store.Find(oldTemplateUrl, schema, "shop.example/gone/**"));
        Assert.NotNull(_store.Find(_url, schema));
        Assert.NotNull(_store.Find(workingOld, schema));
        using var repository = new Repository(_directory);
        Assert.StartsWith("Prune 2 unused scripts", repository.Head.Tip.MessageShort, StringComparison.Ordinal);
        Assert.False(repository.RetrieveStatus().IsDirty);
    }

    [Fact]
    public void Prune_WithNothingStaleCommitsNothing()
    {
        _store.Save(_url, SchemaJson.Create<Product>(), "return \"{}\";");

        Assert.Equal(0, _store.Prune(TimeSpan.FromDays(30)));

        using var repository = new Repository(_directory);
        Assert.Single(repository.Commits);
    }

    [Fact]
    public void Saves_FromSeveralStoreInstancesOnOneFolderAllLand()
    {
        var schema = SchemaJson.Create<Product>();
        const int perStore = 8;

        Parallel.For(0, 4, store =>
        {
            var instance = new ScriptStore(_directory);
            for (var index = 0; index < perStore; index++)
            {
                instance.Save(new Uri($"https://shop.example/{store}/{index}"), schema, $"return \"{store}-{index}\";");
            }
        });

        AssertAllSaved(4 * perStore);
    }

    [Fact]
    public async Task Saves_FromTwoProcessesOnOneFolderAllLand()
    {
        if (Environment.GetEnvironmentVariable(WorkerDirectoryVariable) is not null)
        {
            return;
        }

        var ct = TestContext.Current.CancellationToken;
        var processes = Enumerable.Range(0, 2).Select(index => StartWorker(index, _directory)).ToList();

        try
        {
            // Reading output concurrently keeps a chatty child from blocking on a full pipe.
            var outputs = processes.Select(process => process.StandardOutput.ReadToEndAsync(ct)).ToList();
            for (var index = 0; index < processes.Count; index++)
            {
                await processes[index].WaitForExitAsync(ct);
                Assert.True(processes[index].ExitCode == 0, await outputs[index]);
            }
        }
        finally
        {
            foreach (var process in processes)
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit();
                }

                process.Dispose();
            }
        }

        AssertAllSaved(2 * WorkerSaves);
    }

    // The two-process test runs this same test assembly again; the child runs only this method, and only when told to.
    [Fact]
    public void SaveWorker_RunsOnlyInAChildOfTheTwoProcessTest()
    {
        if (Environment.GetEnvironmentVariable(WorkerDirectoryVariable) is not { } directory)
        {
            return;
        }

        var worker = Environment.GetEnvironmentVariable(WorkerIndexVariable);
        var store = new ScriptStore(directory);
        for (var index = 0; index < WorkerSaves; index++)
        {
            store.Save(new Uri($"https://shop.example/{worker}/{index}"), SchemaJson.Create<Product>(), $"return \"{worker}-{index}\";");
        }
    }

    [Fact]
    public void Remote_SharesScriptsBetweenStoresAndMergesBothSides()
    {
        var schema = SchemaJson.Create<Product>();
        var remote = Path.Combine(Path.GetTempPath(), $"sanare-remote-{Guid.NewGuid():N}");
        var otherDirectory = Path.Combine(Path.GetTempPath(), $"sanare-store-{Guid.NewGuid():N}");
        try
        {
            Repository.Init(remote, isBare: true);
            var first = new ScriptStore(_directory, new Uri(remote).AbsoluteUri);
            var other = new ScriptStore(otherDirectory, new Uri(remote).AbsoluteUri);
            var otherUrl = new Uri("https://shop.example/products/gadget");
            first.Save(_url, schema, "return \"first\";");
            Assert.Null(first.LastSyncError);

            other.Sync();
            other.Save(otherUrl, schema, "return \"other\";");
            first.Sync();

            Assert.Null(other.LastSyncError);
            Assert.Equal("return \"first\";", other.Find(_url, schema)?.Script);
            Assert.Equal("return \"other\";", first.Find(otherUrl, schema)?.Script);
            Assert.Null(first.LastSyncError);
        }
        finally
        {
            ForceDelete(remote);
            ForceDelete(otherDirectory);
        }
    }

    [Fact]
    public void Remote_KeepsSyncingAfterTwoMachinesVerifiedTheSameScriptOnDifferentPages()
    {
        var schema = SchemaJson.Create<Product>();
        const string template = "shop.example/products/**";
        var remote = Path.Combine(Path.GetTempPath(), $"sanare-remote-{Guid.NewGuid():N}");
        var otherDirectory = Path.Combine(Path.GetTempPath(), $"sanare-store-{Guid.NewGuid():N}");
        try
        {
            Repository.Init(remote, isBare: true);
            var remoteUrl = new Uri(remote).AbsoluteUri;
            var first = new ScriptStore(_directory, remoteUrl);
            var other = new ScriptStore(otherDirectory, remoteUrl);
            first.Save(_url, schema, "return \"shared\";", template: template);
            other.Sync();

            first.RecordVerification(new Uri("https://shop.example/products/a"), schema, template);
            other.RecordVerification(new Uri("https://shop.example/products/b"), schema, template);
            first.Sync();
            other.Sync();
            first.Save(new Uri("https://shop.example/later"), schema, "return \"later\";");
            other.Sync();

            Assert.NotNull(other.Find(new Uri("https://shop.example/later"), schema));
            Assert.Equal("return \"shared\";", other.Find(_url, schema, template)?.Script);
        }
        finally
        {
            ForceDelete(remote);
            ForceDelete(otherDirectory);
        }
    }

    [Fact]
    public void Remote_FailureNeverFailsTheSaveAndIsReported()
    {
        var store = new ScriptStore(_directory, new Uri(Path.Combine(Path.GetTempPath(), $"sanare-missing-{Guid.NewGuid():N}")).AbsoluteUri);

        var saved = store.Save(_url, SchemaJson.Create<Product>(), "return \"{}\";");

        Assert.Equal("return \"{}\";", store.Find(_url, SchemaJson.Create<Product>())?.Script);
        Assert.NotNull(saved.Commit);
        Assert.NotNull(store.LastSyncError);
    }

    private const int WorkerSaves = 6;
    private const string WorkerDirectoryVariable = "SANARE_STORE_WORKER_DIRECTORY";
    private const string WorkerIndexVariable = "SANARE_STORE_WORKER_INDEX";

    private static Process StartWorker(int index, string directory)
    {
        var info = new ProcessStartInfo(Environment.ProcessPath!, ["-method", $"{typeof(ScriptStoreTests).FullName}.{nameof(SaveWorker_RunsOnlyInAChildOfTheTwoProcessTest)}"])
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        info.Environment[WorkerDirectoryVariable] = directory;
        info.Environment[WorkerIndexVariable] = index.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return Process.Start(info)!;
    }

    private void AssertAllSaved(int expected)
    {
        using var repository = new Repository(_directory);
        Assert.Equal(expected, repository.Commits.Count());
        Assert.Equal(expected * 2, repository.Head.Tip.Tree.Count);
        Assert.False(repository.RetrieveStatus().IsDirty);
    }

    [Fact]
    public void FileName_WithoutInputsKeepsTheNameScriptsHadBeforeInputsExisted()
    {
        var schema = SchemaJson.Parse("""{"type":"object","properties":{"name":{"type":"string"}}}""");

        Assert.Equal("shop-example-products-widget-19ebdc0dd2fd.csx", ScriptStore.FileName(_url, schema));
        Assert.Equal(ScriptStore.FileName(_url, schema), ScriptStore.FileName(_url, schema, null, ScriptInputSignature.For(ScriptInputs.None)));
        Assert.Equal(ScriptStore.FileName(_url, schema), ScriptStore.FileName(_url, schema, null, ScriptInputSignature.For(null)));
    }

    [Fact]
    public void FileName_IsTheSameForDifferentValuesOfOneShape()
    {
        var schema = SchemaJson.Create<Product>();

        Assert.Equal(Name(schema, ScriptInputs.From(new { size = "S" })), Name(schema, ScriptInputs.From(new { size = "L" })));
        Assert.Equal(Name(schema, ScriptInputs.From(new { width = 10 })), Name(schema, ScriptInputs.From(new { width = 10.5 })));
    }

    [Fact]
    public void FileName_IgnoresTheKindOfScalarValueAndWhetherAnArrayHasItems()
    {
        var schema = SchemaJson.Create<Product>();

        Assert.Equal(Name(schema, new ScriptInputs(SchemaJson.Parse("""{"a":null}"""))), Name(schema, new ScriptInputs(SchemaJson.Parse("""{"a":"x"}"""))));
        Assert.Equal(Name(schema, new ScriptInputs(SchemaJson.Parse("""{"a":[]}"""))), Name(schema, new ScriptInputs(SchemaJson.Parse("""{"a":["x"]}"""))));
        Assert.Equal(Name(schema, new ScriptInputs(SchemaJson.Parse("""{"a":1}"""))), Name(schema, new ScriptInputs(SchemaJson.Parse("""{"a":"1"}"""))));
        Assert.Equal(Name(schema, new ScriptInputs(SchemaJson.Parse("""{"o":{"a":null}}"""))), Name(schema, new ScriptInputs(SchemaJson.Parse("""{"o":{"a":true}}"""))));
        Assert.NotEqual(Name(schema, new ScriptInputs(SchemaJson.Parse("""{"o":{"a":1}}"""))), Name(schema, new ScriptInputs(SchemaJson.Parse("""{"o":{"b":1}}"""))));
    }

    [Fact]
    public void FileName_KeysAnExplicitInputSchemaOnItsFullText()
    {
        var schema = SchemaJson.Create<Product>();
        var values = SchemaJson.Parse("""{"a":"x"}""");

        Assert.NotEqual(
            Name(schema, new ScriptInputs(values, SchemaJson.Parse("""{"type":"object","properties":{"a":{"type":"string"}}}"""))),
            Name(schema, new ScriptInputs(values, SchemaJson.Parse("""{"type":"object","properties":{"a":{"type":"number"}}}"""))));
    }

    [Fact]
    public void FindAndGetHealth_BindUnambiguouslyWhenTheInputsArgumentIsNull()
    {
        var schema = SchemaJson.Create<Product>();
        var browser = new ExternalBrowserSession(new Uri("http://127.0.0.1:1"));
        var runner = new PlaywrightScriptRunner(browser);
        var extractor = new ScriptedExtractor(new ExtractionScriptAuthor(new ChatClientAgentFactory(new ScriptedChatClient()), browser, runner), runner, _store);

        Assert.Null(_store.Find(_url, schema, null));
        Assert.NotNull(extractor.GetHealth(_url, schema, null));
        Assert.Null(_store.Find(_url, schema, ScriptInputs.From(new { size = "S" }), null));
    }

    [Fact]
    public void FileName_DiffersFromTheNameWithoutInputsAndForADifferentValueShape()
    {
        var schema = SchemaJson.Create<Product>();
        var size = Name(schema, ScriptInputs.From(new { size = "S" }));

        Assert.NotEqual(ScriptStore.FileName(_url, schema), size);
        Assert.NotEqual(size, Name(schema, ScriptInputs.From(new { colour = "S" })));
    }

    [Fact]
    public void FileName_DiffersForDifferentFileInputNamesButNotFileBytesOrNames()
    {
        var schema = SchemaJson.Create<Product>();
        var empty = ScriptInputs.None.Values;
        var drawing = new ScriptInputs(empty) { Files = { ["drawing"] = new ScriptFile("a.pdf", "application/pdf", [1, 2]) } };
        var sameInput = new ScriptInputs(empty) { Files = { ["drawing"] = new ScriptFile("b.pdf", "application/pdf", [9]) } };
        var other = new ScriptInputs(empty) { Files = { ["logo"] = new ScriptFile("a.pdf", "application/pdf", [1, 2]) } };

        Assert.Equal(Name(schema, drawing), Name(schema, sameInput));
        Assert.NotEqual(Name(schema, drawing), Name(schema, other));
    }

    [Fact]
    public void FileName_IgnoresPropertyOrderInAnExplicitInputSchema()
    {
        var schema = SchemaJson.Create<Product>();
        var values = SchemaJson.Parse("""{"size":"S","qty":1}""");
        var first = new ScriptInputs(values, SchemaJson.Parse("""{"type":"object","properties":{"size":{"type":"string"},"qty":{"type":"integer"}}}"""));
        var second = new ScriptInputs(values, SchemaJson.Parse("""{ "properties":{"qty":{"type":"integer"},"size":{"type":"string"}}, "type":"object" }"""));

        Assert.Equal(Name(schema, first), Name(schema, second));
    }

    [Fact]
    public void Save_WithInputsStoresADifferentScriptThanWithout_AndFindReachesItByTheSameShape()
    {
        var schema = SchemaJson.Create<Product>();
        var plain = _store.Save(_url, schema, "return \"plain\";");
        var configured = _store.Save(_url, schema, "return \"configured\";", null, null, null, ScriptInputs.From(new { size = "S" }));

        Assert.NotEqual(plain.Path, configured.Path);
        Assert.Equal("return \"plain\";", _store.Find(_url, schema)?.Script);
        Assert.Equal("return \"configured\";", _store.Find(_url, schema, ScriptInputs.From(new { size = "L" }), null)?.Script);
        Assert.Null(_store.Find(_url, schema, ScriptInputs.From(new { colour = "S" }), null));
        Assert.Equal(2, _store.List().Count);
    }

    [Fact]
    public void Save_WithoutInputsWritesMetadataWithoutAnInputSchema()
    {
        var saved = _store.Save(_url, SchemaJson.Create<Product>(), "return \"{}\";");

        Assert.DoesNotContain("inputSchema", File.ReadAllText(Path.ChangeExtension(saved.Path, ".json")), StringComparison.Ordinal);
    }

    [Fact]
    public void Save_WithInputsRecordsTheInputShapeButNeverTheValuesOrFileBytes()
    {
        var inputs = new ScriptInputs(SchemaJson.Parse("""{"size":"secret-value"}""")) { Files = { ["drawing"] = new ScriptFile("a.pdf", "application/pdf", [1, 2]) } };

        var saved = _store.Save(_url, SchemaJson.Create<Product>(), "return \"{}\";", null, null, null, inputs);

        var metadata = File.ReadAllText(Path.ChangeExtension(saved.Path, ".json"));
        Assert.Contains("inputSchema", metadata, StringComparison.Ordinal);
        Assert.Contains("drawing", metadata, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-value", metadata, StringComparison.Ordinal);
    }

    [Fact]
    public void RecordVerificationAndHistory_UseTheInputKey()
    {
        var schema = SchemaJson.Create<Product>();
        var inputs = ScriptInputs.From(new { size = "S" });
        _store.Save(_url, schema, "return \"{}\";", null, null, null, inputs);
        _time.Advance(TimeSpan.FromDays(2));

        Assert.True(_store.RecordVerification(_url, schema, inputs, null));
        Assert.Equal(2, _store.History(_url, schema, inputs, null).Count);
        Assert.Empty(_store.History(_url, schema));
    }

    private string Name(JsonElement schema, ScriptInputs inputs) => ScriptStore.FileName(_url, schema, null, ScriptInputSignature.For(inputs));

    private static void ForceDelete(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return;
        }

        // Git marks object files read-only, which Directory.Delete refuses on Windows.
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(directory, recursive: true);
    }

    public void Dispose() => ForceDelete(_directory);
}
