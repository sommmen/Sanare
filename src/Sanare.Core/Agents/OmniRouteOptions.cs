namespace Sanare.Core.Agents;

/// <summary>
/// Where agent completions come from: an OpenAI-compatible OmniRoute gateway, addressed by a model alias.
/// </summary>
public sealed record OmniRouteOptions
{
    /// <summary>Environment variable naming the gateway's OpenAI-compatible endpoint.</summary>
    public const string BaseUrlVariable = "SANARE_MODEL_BASE_URL";

    /// <summary>Environment variable naming the model alias to request.</summary>
    public const string ModelVariable = "SANARE_MODEL";

    /// <summary>Environment variable carrying the optional gateway credential.</summary>
    public const string ApiKeyVariable = "OMNIROUTE_API_KEY";

    /// <summary>The default OmniRoute alias; which vendor model it resolves to is the gateway's business.</summary>
    public const string DefaultModel = "daily-coding";

    /// <summary>The locally hosted OmniRoute gateway.</summary>
    public static readonly Uri DefaultBaseUrl = new("http://127.0.0.1:20128/v1");

    /// <summary>Gets the OpenAI-compatible endpoint completions are routed through.</summary>
    public Uri BaseUrl { get; init; } = DefaultBaseUrl;

    /// <summary>Gets the model alias, never a vendor model name.</summary>
    public string Model { get; init; } = DefaultModel;

    /// <summary>Gets the gateway credential, or <see langword="null"/> for an unauthenticated gateway.</summary>
    public string? ApiKey { get; init; }

    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("BaseUrl = ").Append(BaseUrl)
            .Append(", Model = ").Append(Model)
            .Append(", ApiKey = ").Append(ApiKey is null ? "<none>" : "<redacted>");
        return true;
    }

    /// <summary>Reads the options from the process environment, falling back to the local gateway defaults.</summary>
    public static OmniRouteOptions FromEnvironment() => FromVariables(Environment.GetEnvironmentVariable);

    internal static OmniRouteOptions FromVariables(Func<string, string?> read)
    {
        var baseUrl = Uri.TryCreate(read(BaseUrlVariable), UriKind.Absolute, out var parsed) ? parsed : DefaultBaseUrl;
        var model = read(ModelVariable);
        var apiKey = read(ApiKeyVariable);

        return new OmniRouteOptions
        {
            BaseUrl = baseUrl,
            Model = string.IsNullOrWhiteSpace(model) ? DefaultModel : model,
            ApiKey = string.IsNullOrWhiteSpace(apiKey) ? null : apiKey,
        };
    }
}
