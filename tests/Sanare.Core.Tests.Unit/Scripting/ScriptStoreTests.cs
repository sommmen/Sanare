using LibGit2Sharp;
using Sanare.Core.Extraction;
using Sanare.Core.Scripting;

namespace Sanare.Core.Tests.Unit.Scripting;

public sealed class ScriptStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"sanare-store-{Guid.NewGuid():N}");
    private readonly ScriptStore _store;
    private readonly Uri _url = new("https://shop.example/products/widget?id=1");

    public ScriptStoreTests() => _store = new ScriptStore(_directory);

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

        var saved = _store.Save(_url, schema, "return \"{}\";", ["$.name"]);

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
        var saved = _store.Save(_url, schema, "return \"{}\";", ["$.name"]);

        var found = _store.Find(_url, schema);

        Assert.NotNull(found);
        Assert.Equal("return \"{}\";", found.Script);
        Assert.Equal(saved.Path, found.Path);
        Assert.Equal(saved.Commit, found.Commit);
        Assert.EndsWith(".csx", found.Path, StringComparison.Ordinal);
        Assert.StartsWith("shop-example-products-widget-", Path.GetFileName(found.Path), StringComparison.Ordinal);
        Assert.Equal(["$.name"], found.ExpectedFields);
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

    public void Dispose()
    {
        if (!Directory.Exists(_directory))
        {
            return;
        }

        // Git marks object files read-only, which Directory.Delete refuses on Windows.
        foreach (var file in Directory.EnumerateFiles(_directory, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(_directory, recursive: true);
    }
}
