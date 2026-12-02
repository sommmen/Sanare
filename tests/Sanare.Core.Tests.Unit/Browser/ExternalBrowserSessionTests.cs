using Sanare.Core.Browser;

namespace Sanare.Core.Tests.Unit.Browser;

public class ExternalBrowserSessionTests
{
    [Theory]
    [InlineData("9260", "http://127.0.0.1:9260/", BrowserProtocol.Cdp)]
    [InlineData("http://127.0.0.1:9260", "http://127.0.0.1:9260/", BrowserProtocol.Cdp)]
    [InlineData("ws://127.0.0.1:9222/devtools/browser/abc", "ws://127.0.0.1:9222/devtools/browser/abc", BrowserProtocol.Cdp)]
    [InlineData("ws://127.0.0.1:53146/session?devtools=6011", "ws://127.0.0.1:53146/session?devtools=6011", BrowserProtocol.WebDriverBiDi)]
    public void ParsesPortsAndUrlsAndInfersTheProtocol(string value, string endpoint, BrowserProtocol protocol)
    {
        var session = new ExternalBrowserSession(ExternalBrowserSession.ParseEndpoint(value)!);

        Assert.Equal(new Uri(endpoint), session.Endpoint);
        Assert.Equal(protocol, session.Protocol);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    [InlineData("0")]
    [InlineData("70000")]
    [InlineData("file:///tmp/x")]
    [InlineData("not a url")]
    public void ParseEndpoint_RejectsInvalidValues(string? value) =>
        Assert.Null(ExternalBrowserSession.ParseEndpoint(value));
}
