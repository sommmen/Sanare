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
    public void Find_ReturnsNullUntilSaved() =>
        Assert.Null(_store.Find(_url, SchemaJson.Create<Product>()));

    [Fact]
    public void Save_ThenFind_ReturnsTheScriptAsAReadableCsxFile()
    {
        var schema = SchemaJson.Create<Product>();

        var saved = _store.Save(_url, schema, "return \"{}\";", ["$.name"]);
        var found = _store.Find(_url, schema);

        Assert.NotNull(found);
        Assert.Equal("return \"{}\";", found.Script);
        Assert.Equal(saved.Path, found.Path);
        Assert.EndsWith(".csx", found.Path, StringComparison.Ordinal);
        Assert.StartsWith("shop-example-products-widget-", Path.GetFileName(found.Path), StringComparison.Ordinal);
        Assert.True(File.Exists(Path.ChangeExtension(found.Path, ".json")));
        Assert.Equal(["$.name"], found.ExpectedFields);
    }

    [Fact]
    public void Scripts_AreKeptPerUrlAndPerSchema()
    {
        var schema = SchemaJson.Create<Product>();
        _store.Save(_url, schema, "return \"product\";");

        Assert.Null(_store.Find(_url, SchemaJson.Create<Other>()));
        Assert.Null(_store.Find(new Uri("https://shop.example/products/widget?id=2"), schema));
    }

    [Fact]
    public void Delete_RemovesTheScript()
    {
        var schema = SchemaJson.Create<Product>();
        _store.Save(_url, schema, "return \"{}\";");

        _store.Delete(_url, schema);

        Assert.Null(_store.Find(_url, schema));
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }
}
