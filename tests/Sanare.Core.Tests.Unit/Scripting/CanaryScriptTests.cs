using System.Text.Json;
using Sanare.Core.Extraction;
using Sanare.Core.Scripting;

namespace Sanare.Core.Tests.Unit.Scripting;

public class CanaryScriptTests
{
    [Fact]
    public void CommittedScript_IsKeyedToTheCurrentSampleSchema()
    {
        var root = RepositoryRoot();
        var directory = Path.Combine(root, "canary", "lenovo-yoga-tab-gen-2");
        var script = Assert.Single(Directory.GetFiles(directory, "*.csx"));
        using var document = JsonDocument.Parse(File.ReadAllText(Path.ChangeExtension(script, ".json")));
        var metadata = document.RootElement;
        var url = new Uri(metadata.GetProperty("url").GetString()!);
        var schema = SchemaJson.Parse(File.ReadAllText(Path.Combine(root, "samples", "Sanare.Sample", "Schemas", "tablet-specs.schema.json")));

        Assert.Equal(ScriptStore.FileName(url, schema), Path.GetFileName(script));
        Assert.True(
            JsonElement.DeepEquals(schema, metadata.GetProperty("schema")),
            "The sidecar's schema snapshot differs from tablet-specs.schema.json; re-key the committed canary script.");
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Sanare.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Sanare.slnx was not found above the test output.");
    }
}
