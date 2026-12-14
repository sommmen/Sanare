using Sanare.Core.Scripting;

namespace Sanare.Core.Tests.Unit.Scripting;

public class ScriptGuardTests
{
    [Theory]
    [InlineData("System.IO.File.WriteAllText(\"x\", \"y\"); return \"{}\";", "System.IO.File")]
    [InlineData("var text = System.IO.File.ReadAllText(\"secrets\"); return text;", "System.IO.File")]
    [InlineData("System.Diagnostics.Process.Start(\"calc\"); return \"{}\";", "System.Diagnostics.Process")]
    [InlineData("var http = new System.Net.Http.HttpClient(); return await http.GetStringAsync(Url);", "System.Net.Http.HttpClient")]
    [InlineData("return Environment.GetEnvironmentVariable(\"OMNIROUTE_API_KEY\");", "System.Environment")]
    [InlineData("var t = Type.GetType(\"System.IO.File\"); return \"{}\";", "System.Type")]
    [InlineData("var o = Activator.CreateInstance(typeof(object)); return \"{}\";", "System.Activator")]
    [InlineData("var m = typeof(string).GetMethods(); return \"{}\";", "System.Type")]
    [InlineData("AppDomain.CurrentDomain.GetAssemblies(); return \"{}\";", "System.AppDomain")]
    [InlineData("var g = GC.GetTotalMemory(false); return \"{}\";", "System.GC")]
    [InlineData("Console.WriteLine(Url); return \"{}\";", "System.Console")]
    [InlineData("await System.Threading.Tasks.Task.Run(() => System.IO.Directory.Delete(\"/\", true)); return \"{}\";", "System.IO.Directory")]
    [InlineData("var list = new List<System.IO.FileInfo>(); return \"{}\";", "System.IO.FileInfo")]
    [InlineData("var info = JsonSerializer.Deserialize<System.IO.FileInfo>(\"{}\"); return \"{}\";", "System.IO.FileInfo")]
    public void Compile_RefusesApisOutsideThePage(string script, string api)
    {
        var problems = PlaywrightScriptRunner.Compile(script);

        Assert.Contains(problems, problem => problem.Contains(api, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("#r \"System.IO.dll\"\nreturn \"{}\";")]
    [InlineData("#load \"other.csx\"\nreturn \"{}\";")]
    public void Compile_RefusesLoadingOtherCode(string script) =>
        Assert.NotEmpty(PlaywrightScriptRunner.Compile(script));

    [Fact]
    public void Compile_RefusesDynamic() =>
        Assert.NotEmpty(PlaywrightScriptRunner.Compile("dynamic page = Page; return page.Url;"));

    [Fact]
    public void Compile_AllowsJsonGetWrapper() =>
        Assert.Empty(PlaywrightScriptRunner.Compile("var response = await Http.GetJsonAsync(Url); return response.Body.GetRawText();"));

    [Fact]
    public void Compile_AllowsReadingTheTextOfAPdfThroughTheHostApi() =>
        Assert.Empty(PlaywrightScriptRunner.Compile("var pdf = await Http.GetPdfTextAsync(Url); return JsonSerializer.Serialize(new { rows = pdf.Text.Split('\\n').Length, pages = pdf.Pages.Count });"));

    [Fact]
    public void Compile_AllowsTheDocumentedPdfTariffScript() =>
        Assert.Empty(PlaywrightScriptRunner.Compile("""
            await Page.GotoAsync(Url);
            var href = await Page.Locator("a[href$='.pdf']").First.GetAttributeAsync("href");
            var pdf = await Http.GetPdfTextAsync(new Uri(new Uri(Url), href).AbsoluteUri);
            var rows = pdf.Text.Split('\n')
                .Select(line => line.Split('\t'))
                .Where(cells => cells.Length >= 2)
                .Select(cells => new { zone = cells[0], price = cells[^1] });
            return JsonSerializer.Serialize(new { rows });
            """));

    [Theory]
    [InlineData("var bytes = System.IO.File.ReadAllBytes(\"tariff.pdf\"); return \"{}\";")]
    [InlineData("using var document = UglyToad.PdfPig.PdfDocument.Open(\"tariff.pdf\"); return \"{}\";")]
    [InlineData("var bytes = await new System.Net.Http.HttpClient().GetByteArrayAsync(Url); return \"{}\";")]
    public void Compile_StillRefusesRawFileAndDownloadAccessForDocuments(string script) =>
        Assert.NotEmpty(PlaywrightScriptRunner.Compile(script));

    [Theory]
    [InlineData("var request = Page.APIRequest; return \"{}\";")]
    [InlineData("var context = Page.Context; return \"{}\";")]
    [InlineData("IAPIRequestContext request = null; return \"{}\";")]
    public void Compile_StillRefusesPlaywrightRequestAccess(string script) =>
        Assert.NotEmpty(PlaywrightScriptRunner.Compile(script));

    [Theory]
    [InlineData("""await Page.Locator("input").SetInputFilesAsync(new FilePayload { Name = "a.txt", MimeType = "text/plain", Buffer = new byte[] { 1 } }); return "{}";""", "SetInputFilesAsync")]
    [InlineData("""await Page.Locator("input").SetInputFilesAsync("secret.txt"); return "{}";""", "SetInputFilesAsync")]
    [InlineData("""await Page.SetInputFilesAsync("input", new FilePayload { Name = "a.txt", MimeType = "text/plain", Buffer = new byte[] { 1 } }); return "{}";""", "SetInputFilesAsync")]
    [InlineData("""var chooser = await Page.WaitForFileChooserAsync(); return "{}";""", "IFileChooser")]
    [InlineData("""IFileChooser chooser = null; return "{}";""", "IFileChooser")]
    [InlineData("""var download = await Page.WaitForDownloadAsync(); return "{}";""", "IDownload")]
    [InlineData("""IDownload download = null; await download.SaveAsAsync("x"); return "{}";""", "IDownload")]
    public void Compile_StillRefusesFileUploadsAndDownloadsWrittenInTheScript(string script, string api)
    {
        var problems = PlaywrightScriptRunner.Compile(script);

        Assert.Contains(problems, problem => problem.Contains(api, StringComparison.Ordinal));
    }

    [Fact]
    public void Compile_AllowsInputsAndAttachingANamedFile() =>
        Assert.Empty(PlaywrightScriptRunner.Compile("""
            await Page.GotoAsync(Url);
            var size = Inputs.GetProperty("size").GetString();
            await Page.Locator("#size").SelectOptionAsync(size!);
            await Files.AttachAsync(Page.Locator("input[type=file]"), "drawing");
            var names = string.Join(",", Files.Names);
            return JsonSerializer.Serialize(new Dictionary<string, object?> { ["size"] = size, ["files"] = names });
            """));

    [Fact]
    public void Compile_AllowsTypicalExtractionCode() =>
        Assert.Empty(PlaywrightScriptRunner.Compile("""
            await Page.GotoAsync(Url);

            async Task<string?> FirstText(string selector)
            {
                var loc = Page.Locator(selector);
                if (await loc.CountAsync() == 0) return null;
                var text = (await loc.First.InnerTextAsync()).Trim();
                return text.Length == 0 ? null : Regex.Replace(text, @"\s+", " ");
            }

            var price = await FirstText("#price");
            var tags = new List<string>();
            foreach (var tag in await Page.Locator(".tag").AllInnerTextsAsync())
            {
                tags.Add(tag.Trim().ToLowerInvariant());
            }

            var lang = await Page.Locator("html").GetAttributeAsync("lang");
            var cancelled = CancellationToken.IsCancellationRequested;
            return JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["title"] = await Page.TitleAsync(),
                ["price"] = price is null ? null : decimal.Parse(price.TrimStart('€'), NumberStyles.Number, CultureInfo.InvariantCulture),
                ["tags"] = tags.Distinct().OrderBy(t => t).ToArray(),
                ["language"] = lang?.Split('-', '_')[0],
                ["count"] = Math.Max(0, tags.Count),
                ["seen"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                ["ok"] = !cancelled,
            });
            """));
}
