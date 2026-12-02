using System.Net;
using System.Net.Sockets;
using System.Text;
using GitHub.Copilot;
using Sanare.Core.Agents;
using Sanare.Core.Browser;

namespace Sanare.Core.Tests.Integration.Browser;

public class BrowserAgentTests
{
    private static readonly HttpClient GatewayProbe = new() { Timeout = TimeSpan.FromSeconds(3) };

    [Fact]
    public async Task Agent_ReadsPageTitleThroughCloakBrowser()
    {
        Assert.SkipWhen(
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CLOAKBROWSER_LICENSE_KEY")),
            "CLOAKBROWSER_LICENSE_KEY is not set.");
        var options = OmniRouteOptions.FromEnvironment();
        Assert.SkipUnless(await IsReachableAsync(options.BaseUrl), $"No model gateway at {options.BaseUrl}.");

        var title = $"Sanare {Guid.NewGuid():N}";
        await using var site = await TitlePageServer.StartAsync(title);
        await using var browser = await CloakBrowserSession.LaunchAsync();
        await using var factory = new CopilotAgentFactory(options);
        var agent = await factory.CreateAsync(
            "You browse the web with the agent-browser tools. Reply with the requested value only.",
            new Dictionary<string, McpServerConfig>
            {
                [AgentBrowserMcp.ServerName] = AgentBrowserMcp.CreateServerConfig(browser.CdpEndpoint, $"sanare-test-{Guid.NewGuid():N}"),
            },
            TestContext.Current.CancellationToken);

        var response = await agent.RunAsync(
            $"Open {site.Url} and tell me the page title.",
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains(title, response.Text, StringComparison.Ordinal);
    }

    private static async Task<bool> IsReachableAsync(Uri baseUrl)
    {
        try
        {
            using var response = await GatewayProbe.GetAsync(new Uri(baseUrl, "models"));
            return true;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }

    private sealed class TitlePageServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;

        private TitlePageServer(TcpListener listener, string title)
        {
            _listener = listener;
            Url = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/");
            _loop = ServeAsync(title);
        }

        public Uri Url { get; }

        public static Task<TitlePageServer> StartAsync(string title)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return Task.FromResult(new TitlePageServer(listener, title));
        }

        private async Task ServeAsync(string title)
        {
            var body = Encoding.UTF8.GetBytes($"<!doctype html><html><head><title>{title}</title></head><body>hi</body></html>");
            var header = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    var stream = client.GetStream();
                    var buffer = new byte[4096];
                    _ = await stream.ReadAsync(buffer, _stop.Token);
                    await stream.WriteAsync(header, _stop.Token);
                    await stream.WriteAsync(body, _stop.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (IOException)
                {
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            await _loop;
            _stop.Dispose();
        }
    }
}
