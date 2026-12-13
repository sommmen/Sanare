using System.Reflection;
using System.Text.Json;
using Sanare.ScriptHost;

namespace Sanare.Core.Tests.Unit.Scripting;

public class ScriptHostFilesTests
{
    [Fact]
    public void ScriptRequest_CarriesAFileAsNameFileNameMimeTypeAndBytesOnly()
    {
        var request = new ScriptRequest(
            "http://127.0.0.1:9222",
            "http://example.test/",
            "return \"{}\";",
            1000,
            Inputs: JsonDocument.Parse("""{"size":"S"}""").RootElement.Clone(),
            Files: [new ScriptFilePayload("drawing", "part.txt", "text/plain", [1, 2, 3])]);

        using var document = JsonDocument.Parse(JsonSerializer.Serialize(request));
        var file = Assert.Single(document.RootElement.GetProperty("Files").EnumerateArray());

        Assert.Equal(["Content", "FileName", "MimeType", "Name"], file.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        Assert.Equal("part.txt", file.GetProperty("FileName").GetString());
        Assert.Equal("AQID", file.GetProperty("Content").GetString());
        Assert.Equal("S", document.RootElement.GetProperty("Inputs").GetProperty("size").GetString());
    }

    [Fact]
    public void ScriptFilePayload_HasNoPathLikeMember() =>
        Assert.DoesNotContain(
            typeof(ScriptFilePayload).GetProperties(BindingFlags.Public | BindingFlags.Instance),
            property => property.Name.Contains("Path", StringComparison.OrdinalIgnoreCase));

    [Fact]
    public void ScriptRequest_RoundTripsWithoutInputsOrFilesForOlderCallers()
    {
        var json = """{"Endpoint":"http://127.0.0.1:1","Url":"http://example.test/","Script":"return 1;","TimeoutMilliseconds":5}""";

        var request = JsonSerializer.Deserialize<ScriptRequest>(json)!;

        Assert.Null(request.Inputs);
        Assert.Null(request.Files);
    }

    [Fact]
    public void ScriptFiles_ExposeOnlyTheNamesNotContentOrPaths()
    {
        var files = new ScriptFiles([new ScriptFilePayload("drawing", "part.txt", "text/plain", [1]), new ScriptFilePayload("logo", "l.png", "image/png", [2])]);

        Assert.Equal(["drawing", "logo"], files.Names.Order(StringComparer.Ordinal));
        var members = typeof(ScriptFiles).GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(member => member is not ConstructorInfo and not MethodInfo { IsSpecialName: true })
            .Select(member => member.Name)
            .Order(StringComparer.Ordinal);
        Assert.Equal(["AttachAsync", "Names"], members);
    }

    [Fact]
    public async Task AttachAsync_FailsForAnUnknownNameListingTheAvailableOnes()
    {
        var files = new ScriptFiles([new ScriptFilePayload("drawing", "part.txt", "text/plain", [1])]);

        var exception = await Assert.ThrowsAsync<KeyNotFoundException>(() => files.AttachAsync(null!, "logo"));

        Assert.Contains("No file input named 'logo'", exception.Message, StringComparison.Ordinal);
        Assert.Contains("drawing", exception.Message, StringComparison.Ordinal);
    }
}
