using Sanare.Core.Extraction;
using Sanare.Core.Scripting;

namespace Sanare.Core.Tests.Unit.Scripting;

public class PlaywrightScriptRunnerTests
{
    private sealed record Product(string? Name, decimal? Price);

    [Fact]
    public void Compile_AcceptsAScriptUsingTheGlobals() =>
        Assert.Empty(PlaywrightScriptRunner.Compile("""
            await Page.GotoAsync(Url);
            var name = await Page.Locator("h1").First.TextContentAsync();
            return JsonSerializer.Serialize(new { name });
            """));

    [Fact]
    public void Compile_ReportsErrorsWithTheirLocation()
    {
        var errors = PlaywrightScriptRunner.Compile("return Page.NoSuchMethod();");

        Assert.Single(errors);
        Assert.Contains("NoSuchMethod", errors[0], StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_ReturnsMatchingOutput()
    {
        var data = PlaywrightScriptRunner.Validate("""{"name":"Widget","price":null}""", SchemaJson.Create<Product>());

        Assert.Equal("Widget", data.GetProperty("name").GetString());
    }

    [Theory]
    [InlineData("not json", ScriptFailure.InvalidOutput)]
    [InlineData(null, ScriptFailure.InvalidOutput)]
    [InlineData("""{"price":"cheap"}""", ScriptFailure.InvalidOutput)]
    [InlineData("""{"name":null,"price":null}""", ScriptFailure.NoData)]
    public void Validate_FlagsBrokenOutput(string? output, ScriptFailure failure)
    {
        var exception = Assert.Throws<ScriptBrokenException>(() => PlaywrightScriptRunner.Validate(output, SchemaJson.Create<Product>()));

        Assert.Equal(failure, exception.Failure);
    }

    [Fact]
    public void Validate_FlagsFieldsThatWereFilledWhenTheScriptWasWrittenButAreNowEmpty()
    {
        var exception = Assert.Throws<ScriptBrokenException>(() =>
            PlaywrightScriptRunner.Validate("""{"name":"Widget","price":null}""", SchemaJson.Create<Product>(), ["$.name", "$.price"]));

        Assert.Equal(ScriptFailure.MissingFields, exception.Failure);
        Assert.Contains("$.price", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_AcceptsOutputThatStillFillsTheExpectedFields() =>
        PlaywrightScriptRunner.Validate("""{"name":"Gadget","price":1.5}""", SchemaJson.Create<Product>(), ["$.name", "$.price"]);
}
