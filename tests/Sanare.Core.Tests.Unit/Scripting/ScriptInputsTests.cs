using System.Text.Json;
using Sanare.Core.Extraction;
using Sanare.Core.Scripting;
using Sanare.ScriptHost;

namespace Sanare.Core.Tests.Unit.Scripting;

public class ScriptInputsTests
{
    private static ScriptFile File(string fileName = "part.txt", int length = 3) => new(fileName, "text/plain", new byte[length]);

    [Fact]
    public void None_IsEmptyAndHoldsAnEmptyObject()
    {
        Assert.True(ScriptInputs.None.IsEmpty);
        Assert.Equal(JsonValueKind.Object, ScriptInputs.None.Values.ValueKind);
        Assert.Empty(ScriptInputs.None.Files);
    }

    [Fact]
    public void From_SerializesTheObjectAsCamelCaseValues()
    {
        var inputs = ScriptInputs.From(new { Size = "S", Quantity = 2 });

        Assert.False(inputs.IsEmpty);
        Assert.Equal("S", inputs.Values.GetProperty("size").GetString());
        Assert.Equal(2, inputs.Values.GetProperty("quantity").GetInt32());
    }

    [Fact]
    public void IsEmpty_IsFalseWithOnlyAFile()
    {
        var inputs = ScriptInputs.None;
        inputs = new ScriptInputs(inputs.Values) { Files = { ["drawing"] = File() } };

        Assert.False(inputs.IsEmpty);
    }

    [Fact]
    public void Validate_RejectsAFileOverTheLimitNamingTheFileAndTheLimit()
    {
        var inputs = new ScriptInputs(ScriptInputs.None.Values) { Files = { ["drawing"] = File("part.pdf", ScriptInputs.MaxFileBytes + 1) } };

        var exception = Assert.Throws<ScriptInputException>(inputs.Validate);

        Assert.Contains("'drawing'", exception.Message, StringComparison.Ordinal);
        Assert.Contains("part.pdf", exception.Message, StringComparison.Ordinal);
        Assert.Contains("5 MB", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_AcceptsAFileOfExactlyTheLimit()
    {
        var inputs = new ScriptInputs(ScriptInputs.None.Values) { Files = { ["drawing"] = File("part.pdf", ScriptInputs.MaxFileBytes) } };

        inputs.Validate();
    }

    [Theory]
    [InlineData("C:\\secret\\part.txt")]
    [InlineData("..\\part.txt")]
    [InlineData("/etc/passwd")]
    [InlineData("dir/part.txt")]
    [InlineData("")]
    [InlineData("  ")]
    public void Validate_RejectsAFileNameThatIsNotAPlainName(string fileName)
    {
        var inputs = new ScriptInputs(ScriptInputs.None.Values) { Files = { ["drawing"] = File(fileName) } };

        Assert.Throws<ScriptInputException>(inputs.Validate);
    }

    [Fact]
    public void Validate_RejectsABlankInputNameAndABlankMimeType()
    {
        var blankName = new ScriptInputs(ScriptInputs.None.Values) { Files = { [" "] = File() } };
        var blankMime = new ScriptInputs(ScriptInputs.None.Values) { Files = { ["drawing"] = new ScriptFile("part.txt", " ", [1]) } };

        Assert.Throws<ScriptInputException>(blankName.Validate);
        Assert.Throws<ScriptInputException>(blankMime.Validate);
    }

    [Theory]
    [InlineData("5")]
    [InlineData("\"S\"")]
    [InlineData("[1]")]
    [InlineData("null")]
    public void Validate_RejectsValuesThatAreNotAnObject(string json)
    {
        var inputs = new ScriptInputs(SchemaJson.Parse(json));

        Assert.Throws<ScriptInputException>(inputs.Validate);
    }

    [Fact]
    public void Validate_RejectsValuesThatBreakTheExplicitSchema()
    {
        var schema = SchemaJson.Parse("""{"type":"object","properties":{"size":{"enum":["S","L"]}},"required":["size"]}""");

        Assert.Throws<ScriptInputException>(new ScriptInputs(SchemaJson.Parse("""{"size":"XL"}"""), schema).Validate);
        Assert.Throws<ScriptInputException>(new ScriptInputs(SchemaJson.Parse("{}"), schema).Validate);
        new ScriptInputs(SchemaJson.Parse("""{"size":"L"}"""), schema).Validate();
    }

    [Fact]
    public void Validate_RejectsAnOptionalValueThatBreaksItsConstraints()
    {
        var schema = SchemaJson.Parse("""{"type":"object","properties":{"size":{"enum":["S","L"]},"quantity":{"type":"integer","maximum":10}}}""");

        Assert.Throws<ScriptInputException>(new ScriptInputs(SchemaJson.Parse("""{"size":"XL"}"""), schema).Validate);
        Assert.Throws<ScriptInputException>(new ScriptInputs(SchemaJson.Parse("""{"quantity":11}"""), schema).Validate);
        new ScriptInputs(SchemaJson.Parse("""{"quantity":3}"""), schema).Validate();
        new ScriptInputs(SchemaJson.Parse("{}"), schema).Validate();
    }

    [Fact]
    public void ReadsGlobal_IsTrueOnlyForAScriptThatReadsTheGlobal()
    {
        Assert.True(ScriptCompiler.ReadsGlobal("""return Inputs.GetProperty("size").GetString();""", "Inputs"));
        Assert.True(ScriptCompiler.ReadsGlobal("""await Files.AttachAsync(Page.Locator("#f"), "doc"); return "{}";""", "Files"));
        Assert.False(ScriptCompiler.ReadsGlobal("""return "{}";""", "Inputs"));
        Assert.False(ScriptCompiler.ReadsGlobal("""var Inputs = "S"; return Inputs;""", "Inputs"));
    }

    [Fact]
    public void Derive_ChangesEnumNumberAndBooleanButKeepsStrings()
    {
        var schema = SchemaJson.Parse("""
            {"type":"object","properties":{
              "size":{"enum":["S","M","L"]},
              "quantity":{"type":"integer","minimum":1,"maximum":5},
              "gift":{"type":"boolean"},
              "note":{"type":"string"}}}
            """);
        var values = SchemaJson.Parse("""{"size":"L","quantity":5,"gift":false,"note":"hi"}""");

        var derived = ScriptInputSignature.Derive(values, schema);

        Assert.Equal("S", derived.GetProperty("size").GetString());
        Assert.Equal(4, derived.GetProperty("quantity").GetInt32());
        Assert.True(derived.GetProperty("gift").GetBoolean());
        Assert.Equal("hi", derived.GetProperty("note").GetString());
    }

    [Fact]
    public void Derive_AddsOneToANumberWithoutBounds()
    {
        var values = SchemaJson.Parse("""{"width":10.5,"count":3}""");

        var derived = ScriptInputSignature.Derive(values, ScriptInputSignature.InputSchema(new ScriptInputs(values)));

        Assert.Equal(11.5, derived.GetProperty("width").GetDouble());
        Assert.Equal(4, derived.GetProperty("count").GetInt64());
    }

    [Fact]
    public void Derive_ReturnsTheSameValuesWhenNothingCanChange()
    {
        var values = SchemaJson.Parse("""{"note":"hi"}""");

        var derived = ScriptInputSignature.Derive(values, ScriptInputSignature.InputSchema(new ScriptInputs(values)));

        Assert.True(JsonElement.DeepEquals(values, derived));
    }
}
