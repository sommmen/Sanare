using Sanare.Core.Agents;

namespace Sanare.Core.Tests.Unit.Agents;

public class OmniRouteOptionsTests
{
    [Fact]
    public void FromVariables_WithNothingSet_TargetsLocalGatewayAlias()
    {
        var options = OmniRouteOptions.FromVariables(_ => null);

        Assert.Equal(new Uri("http://127.0.0.1:20128/v1"), options.BaseUrl);
        Assert.Equal("daily-coding", options.Model);
        Assert.Null(options.ApiKey);
    }

    [Fact]
    public void FromVariables_ReadsOverrides()
    {
        var variables = new Dictionary<string, string>
        {
            [OmniRouteOptions.BaseUrlVariable] = "http://gateway:9000/v1",
            [OmniRouteOptions.ModelVariable] = "daily-coding-low",
            [OmniRouteOptions.ApiKeyVariable] = "secret",
        };

        var options = OmniRouteOptions.FromVariables(variables.GetValueOrDefault);

        Assert.Equal(new Uri("http://gateway:9000/v1"), options.BaseUrl);
        Assert.Equal("daily-coding-low", options.Model);
        Assert.Equal("secret", options.ApiKey);
    }

    [Theory]
    [InlineData("not a url", " ", "")]
    [InlineData("", "", " ")]
    public void FromVariables_IgnoresInvalidOrBlankValues(string baseUrl, string model, string apiKey)
    {
        var variables = new Dictionary<string, string>
        {
            [OmniRouteOptions.BaseUrlVariable] = baseUrl,
            [OmniRouteOptions.ModelVariable] = model,
            [OmniRouteOptions.ApiKeyVariable] = apiKey,
        };

        var options = OmniRouteOptions.FromVariables(variables.GetValueOrDefault);

        Assert.Equal(OmniRouteOptions.DefaultBaseUrl, options.BaseUrl);
        Assert.Equal(OmniRouteOptions.DefaultModel, options.Model);
        Assert.Null(options.ApiKey);
    }
}
