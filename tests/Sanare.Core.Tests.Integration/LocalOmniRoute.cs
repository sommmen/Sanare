using System.Text.Json;
using Sanare.Core.Agents;

namespace Sanare.Core.Tests.Integration;

/// <summary>The OmniRoute gateway on this machine, as configured by <see cref="OmniRouteOptions.FromEnvironment"/>.</summary>
internal static class LocalOmniRoute
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(5) };

    public static OmniRouteOptions Options { get; } = OmniRouteOptions.FromEnvironment();

    /// <summary>Skips the calling test when the gateway does not answer, so suites without one (such as CI) stay green.</summary>
    public static async Task SkipUnlessReachableAsync(CancellationToken cancellationToken)
    {
        var models = await TryListModelsAsync(cancellationToken);
        Assert.SkipWhen(models is null, $"No OmniRoute gateway at {Options.BaseUrl}.");
    }

    /// <summary>Returns the model ids the gateway advertises, or <see langword="null"/> when it is unreachable.</summary>
    public static async Task<IReadOnlyList<string>?> TryListModelsAsync(CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(Options.BaseUrl.ToString().TrimEnd('/') + "/models"));
        if (Options.ApiKey is not null)
        {
            request.Headers.Authorization = new("Bearer", Options.ApiKey);
        }

        try
        {
            using var response = await Http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            return [.. json.RootElement.GetProperty("data").EnumerateArray().Select(model => model.GetProperty("id").GetString()!)];
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }
}
