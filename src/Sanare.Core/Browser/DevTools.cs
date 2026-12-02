using System.Net;
using System.Net.Sockets;

namespace Sanare.Core.Browser;

internal static class DevTools
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(2) };

    public static Uri Endpoint(int port) => new($"http://127.0.0.1:{port}");

    public static int FreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    /// <summary>Polls <c>/json/version</c> until <paramref name="isExpected"/> accepts its body.</summary>
    /// <exception cref="InvalidOperationException">The endpoint never answered as expected.</exception>
    public static async Task WaitForEndpointAsync(
        Uri endpoint,
        Func<string, bool> isExpected,
        string browserName,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow.Add(timeout);

        while (DateTimeOffset.UtcNow < deadline)
        {
            try
            {
                var version = await Http.GetStringAsync(new Uri(endpoint, "json/version"), cancellationToken).ConfigureAwait(false);
                if (isExpected(version))
                {
                    return;
                }
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
            {
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken).ConfigureAwait(false);
        }

        throw new InvalidOperationException($"{browserName}'s DevTools endpoint did not answer at {endpoint}.");
    }
}
