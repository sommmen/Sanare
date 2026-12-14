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
    public void Instructions_OnlyLetFieldsOutsideRequiredBeNull()
    {
        Assert.Contains("Every field not listed in a \"required\" array of the schema is nullable.", ExtractionScriptAuthor.Instructions, StringComparison.Ordinal);
        Assert.Contains("A required field must be filled", ExtractionScriptAuthor.Instructions, StringComparison.Ordinal);
    }

    [Fact]
    public void Instructions_DescribeTheHttpGlobalAndPreferAJsonEndpointOverTheUi()
    {
        Assert.Contains("Http.GetJsonAsync(url)", ExtractionScriptAuthor.Instructions, StringComparison.Ordinal);
        Assert.Contains("prefer Http.GetJsonAsync on it over driving the UI", ExtractionScriptAuthor.Instructions, StringComparison.Ordinal);
        Assert.DoesNotContain("network, reflection", ExtractionScriptAuthor.Instructions, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildPrompt_ForANewScriptMentionsNoPreviousScript()
    {
        var prompt = ExtractionScriptAuthor.BuildPrompt(Url, SchemaJson.Create<Product>(), previousFailure: null);

        Assert.DoesNotContain("Patch it", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("previous script", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildPrompt_WithEmptyInputsIsIdenticalToThePromptWithoutInputs()
    {
        var schema = SchemaJson.Create<Product>();

        Assert.Equal(
            ExtractionScriptAuthor.BuildPrompt(Url, schema, previousFailure: null),
            ExtractionScriptAuthor.BuildPrompt(Url, schema, previousFailure: null, inputs: ScriptInputs.None));
        Assert.Equal(
            ExtractionScriptAuthor.BuildPrompt(Url, schema, previousFailure: null),
            ExtractionScriptAuthor.BuildPrompt(Url, schema, previousFailure: null, inputs: null));
    }

    [Fact]
    public void BuildPrompt_WithInputsListsTheInputSchemaThisRunsValuesAndTheFilesButNotTheirBytes()
    {
        var inputs = new ScriptInputs(SchemaJson.Parse("""{"size":"S"}""")) { Files = { ["drawing"] = new ScriptFile("part.pdf", "application/pdf", new byte[2048]) } };

        var prompt = ExtractionScriptAuthor.BuildPrompt(Url, SchemaJson.Create<Product>(), previousFailure: null, inputs: inputs);

        Assert.Contains("Inputs", prompt, StringComparison.Ordinal);
        Assert.Contains("\"size\"", prompt, StringComparison.Ordinal);
        Assert.Contains("\"S\"", prompt, StringComparison.Ordinal);
        Assert.Contains("drawing", prompt, StringComparison.Ordinal);
        Assert.Contains("part.pdf", prompt, StringComparison.Ordinal);
        Assert.Contains("application/pdf", prompt, StringComparison.Ordinal);
        Assert.Contains("2048", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void Instructions_DescribeReadingALinkedPdfAsTextThatMayHaveNoTextLayer()
    {
        Assert.Contains("Http.GetPdfTextAsync(url)", ExtractionScriptAuthor.Instructions, StringComparison.Ordinal);
        Assert.Contains("without a text layer", ExtractionScriptAuthor.Instructions, StringComparison.Ordinal);
    }

    [Fact]
    public void Instructions_DescribeInputsAndFilesAndKeepFileUploadsBlocked()
    {
        Assert.Contains("JsonElement Inputs", ExtractionScriptAuthor.Instructions, StringComparison.Ordinal);
        Assert.Contains("Files.AttachAsync", ExtractionScriptAuthor.Instructions, StringComparison.Ordinal);
        Assert.Contains("SetInputFiles", ExtractionScriptAuthor.Instructions, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildPrompt_ForADecayNamesTheHealthReasonAndEachDecayedPathWithItsReferencePage()
    {
        var prompt = ExtractionScriptAuthor.BuildPrompt(
            Url,
            SchemaJson.Create<Product>(),
            "battery.capacityMah fill 48% (baseline 96%)",
            "return \"old-script\";",
            [new DecayedPath("$.battery.capacityMah", "https://shop.example/products/3"), new DecayedPath("$.weight", null)]);

        Assert.Contains("battery.capacityMah fill 48% (baseline 96%)", prompt, StringComparison.Ordinal);
        Assert.Contains("- $.battery.capacityMah: https://shop.example/products/3", prompt, StringComparison.Ordinal);
        Assert.Contains("- $.weight\n", prompt, StringComparison.Ordinal);
        Assert.Contains("old-script", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("stopped working", prompt, StringComparison.Ordinal);
    }
}
