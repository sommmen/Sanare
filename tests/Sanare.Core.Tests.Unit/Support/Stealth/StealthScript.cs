using System.Globalization;

namespace Sanare.Core.Tests.Stealth;

/// <summary>The extraction script that visits one stealth page and hands back what it rendered.</summary>
internal static class StealthScript
{
    public const string Schema = """{ "type": "object", "properties": { "title": { "type": "string" }, "text": { "type": "string" }, "html": { "type": "string" } } }""";

    public static string For(StealthPage page)
    {
        ArgumentNullException.ThrowIfNull(page);
        var settle = page.SettleMilliseconds.ToString(CultureInfo.InvariantCulture);
        return $$"""
            await Page.GotoAsync(Url, new PageGotoOptions { Timeout = 45000 });
            await Page.WaitForTimeoutAsync({{settle}});
            for (var attempt = 0; attempt < 15 && (await Page.TitleAsync()).Contains("Just a moment", StringComparison.OrdinalIgnoreCase); attempt++)
            {
                await Page.WaitForTimeoutAsync(1000);
            }

            return JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["title"] = await Page.TitleAsync(),
                ["text"] = await Page.Locator("body").InnerTextAsync(),
                ["html"] = await Page.ContentAsync(),
            });
            """;
    }
}
