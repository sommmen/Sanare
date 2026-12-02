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
        var ct = TestContext.Current.CancellationToken;
        Assert.SkipWhen(
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CLOAKBROWSER_LICENSE_KEY")),
            "CLOAKBROWSER_LICENSE_KEY is not set.");
        var options = OmniRouteOptions.FromEnvironment();
        Assert.SkipUnless(await IsReachableAsync(options.BaseUrl, ct), $"No model gateway at {options.BaseUrl}.");

        var title = $"Sanare {Guid.NewGuid():N}";
        await using var site = TitlePageServer.Start(title);
        await using var browser = await CloakBrowserSession.LaunchAsync(cancellationToken: ct);
        await using var factory = new CopilotAgentFactory(options);
        var agent = await factory.CreateAsync(
            "You browse the web with the agent-browser tools. Reply with the requested value only.",
            new Dictionary<string, McpServerConfig>
            {
                [AgentBrowserMcp.ServerName] = AgentBrowserMcp.CreateServerConfig(browser.CdpEndpoint, $"sanare-test-{Guid.NewGuid():N}"),
            },
            ct);

        var response = await agent.RunAsync($"Open {site.Url} and tell me the page title.", cancellationToken: ct);

        Assert.Contains(title, response.Text, StringComparison.Ordinal);
    }

    private static async Task<bool> IsReachableAsync(Uri baseUrl, CancellationToken ct)
    {
        var models = new Uri(baseUrl.ToString().TrimEnd('/') + "/models");
        try
        {
            using var response = await GatewayProbe.GetAsync(models, ct);
            return response.IsSuccessStatusCode;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return false;
        }
    }

    private sealed class TitlePageServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _stop = new();
        private readonly byte[] _response;
        private readonly Task _loop;

        private TitlePageServer(TcpListener listener, string title)
        {
            _listener = listener;
            Url = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/");
            var body = $"<!doctype html><html><head><title>{title}</title></head><body>hi</body></html>";
            _response = Encoding.UTF8.GetBytes(
                $"HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}");
            _loop = AcceptLoopAsync();
        }

        public Uri Url { get; }

        public static TitlePageServer Start(string title)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return new TitlePageServer(listener, title);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    _ = RespondAsync(client);
                }
                catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException)
                {
                    return;
                }
            }
        }

        // Chromium opens preconnect sockets that never send a request, so each client is served independently
        // with a bounded read rather than blocking the accept loop.
        private async Task RespondAsync(TcpClient client)
        {
            using (client)
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                try
                {
                    var stream = client.GetStream();
                    if (await stream.ReadAsync(new byte[4096], timeout.Token) > 0)
                    {
                        await stream.WriteAsync(_response, timeout.Token);
                    }
                }
                catch (Exception exception) when (exception is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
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
