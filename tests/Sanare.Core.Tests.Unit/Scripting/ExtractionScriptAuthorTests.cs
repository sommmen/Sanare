using Sanare.Core.Extraction;
using Sanare.Core.Scripting;

namespace Sanare.Core.Tests.Unit.Scripting;

public class ExtractionScriptAuthorTests
{
    private static readonly Uri Url = new("https://shop.example/products/widget");

    // ReSharper disable once NotAccessedPositionalProperty.Local - read reflectively by SchemaJson
    private sealed record Product(string? Name);

    [Fact]
    public void BuildPrompt_ForARepairIncludesTheBrokenScriptAndAsksForAPatch()
    {
        var prompt = ExtractionScriptAuthor.BuildPrompt(Url, SchemaJson.Create<Product>(), "Runtime: boom", "return \"old-script\";");

        Assert.Contains("Runtime: boom", prompt, StringComparison.Ordinal);
        Assert.Contains("return \"old-script\";", prompt, StringComparison.Ordinal);
        Assert.Contains("Patch it", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildPrompt_ForANewScriptMentionsNoPreviousScript()
    {
        var prompt = ExtractionScriptAuthor.BuildPrompt(Url, SchemaJson.Create<Product>(), previousFailure: null);

        Assert.DoesNotContain("Patch it", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("previous script", prompt, StringComparison.Ordinal);
    }
}
