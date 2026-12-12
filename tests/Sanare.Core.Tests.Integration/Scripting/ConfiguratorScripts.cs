namespace Sanare.Core.Tests.Integration.Scripting;

/// <summary>Scripts for the configurator fixture page, as a model would submit them for caller inputs.</summary>
internal static class ConfiguratorScripts
{
    public const string SubmitTool = "submit_script";

    public const string Schema = """{"type":"object","properties":{"size":{"type":"string"},"price":{"type":"string"}},"required":["size","price"]}""";

    public const string PriceForSize = """
        await Page.GotoAsync(Url);
        var size = Inputs.GetProperty("size").GetString()!;
        await Page.Locator("#size").SelectOptionAsync(size);
        return JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["size"] = size,
            ["price"] = (await Page.Locator("#price").InnerTextAsync()).Trim(),
        });
        """;

    public const string IgnoresInputs = """
        await Page.GotoAsync(Url);
        return JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["size"] = "S",
            ["price"] = (await Page.Locator("#price").InnerTextAsync()).Trim(),
        });
        """;

    public const string TouchesInputsButReturnsConstantData = """
        await Page.GotoAsync(Url);
        var unused = Inputs.GetRawText().Length;
        return JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["size"] = "S",
            ["price"] = (await Page.Locator("#price").InnerTextAsync()).Trim(),
        });
        """;

    public const string AttachDrawing = """
        await Page.GotoAsync(Url);
        await Files.AttachAsync(Page.Locator("#upload"), "drawing");
        await Page.Locator("#upload-name").WaitForAsync();
        await Page.WaitForFunctionAsync("document.getElementById('upload-line').textContent !== ''");
        return JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["name"] = (await Page.Locator("#upload-name").InnerTextAsync()).Trim(),
            ["size"] = (await Page.Locator("#upload-size").InnerTextAsync()).Trim(),
            ["line"] = (await Page.Locator("#upload-line").InnerTextAsync()).Trim(),
            ["value"] = (await Page.Locator("#upload-value").InnerTextAsync()).Trim(),
        });
        """;

    public const string FileSchema = """{"type":"object","properties":{"name":{"type":"string"},"size":{"type":"string"},"line":{"type":"string"},"value":{"type":"string"}},"required":["name","size","line","value"]}""";

    public const string SetInputFilesInScript = """
        await Page.GotoAsync(Url);
        await Page.Locator("#upload").SetInputFilesAsync(new FilePayload { Name = "x.txt", MimeType = "text/plain", Buffer = new byte[] { 1 } });
        return "{}";
        """;
}
