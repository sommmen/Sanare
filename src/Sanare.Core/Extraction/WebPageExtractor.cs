using System.Text.Json;
using System.Text.Json.Serialization;
using GitHub.Copilot;
using Microsoft.Extensions.AI;
using Sanare.Core.Agents;
using Sanare.Core.Browser;

namespace Sanare.Core.Extraction;

/// <summary>
/// Fills a schema type from a web page: a Copilot-harness agent opens the page with agent-browser, reads it, and submits
/// an instance of the schema through a host tool whose parameters are the schema's JSON Schema.
/// </summary>
/// <remarks>
/// Schema properties should be nullable. The agent is told to leave a field <see langword="null"/> when the page does
/// not show the value, rather than guess.
/// </remarks>
public sealed class WebPageExtractor(CopilotAgentFactory agents, Uri cdpEndpoint)
{
    internal const string SubmitToolName = "submit_extraction";

    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        Converters = { new JsonStringEnumConverter() },
    };

    private const string Instructions =
        "You extract structured data from web pages. Use the agent-browser tools to open the page and read it, for " +
        "example with a snapshot or by reading its text. Fill only values the page actually shows; set a field to null " +
        $"when the page does not show it, never guess. Deliver the result exactly once by calling {SubmitToolName}. If " +
        "it is rejected, correct the arguments and call it again. " + BrowsingEtiquette;

    internal const string BrowsingEtiquette =
        "Page loads are rate limited per site. If a page shows an error such as 429 Too Many Requests, 403 Forbidden or " +
        "a 5xx server error, do not reload it at once: wait the number of seconds the page advises (otherwise 10 " +
        "seconds) with the agent-browser wait tool, then open it again, at most three times.";

    /// <summary>Opens <paramref name="url"/> in the browser and returns the page's data as <typeparamref name="T"/>.</summary>
    /// <exception cref="ExtractionFailedException">The agent finished without submitting a valid result.</exception>
    public async Task<T> ExtractAsync<T>(Uri url, CancellationToken cancellationToken = default)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(url);

        var schema = CreateSchema<T>();
        var submission = new Submission<T>();
        var tool = new SubmitTool(
            SubmitToolName,
            $"Submit the data extracted from the page. Arguments must match the {typeof(T).Name} schema.",
            schema,
            submission.Accept);

        var agent = await agents.CreateAsync(
            Instructions,
            new Dictionary<string, McpServerConfig>
            {
                [AgentBrowserMcp.ServerName] = AgentBrowserMcp.CreateServerConfig(cdpEndpoint, $"sanare-{Guid.NewGuid():N}"),
            },
            [tool],
            cancellationToken).ConfigureAwait(false);

        var response = await agent.RunAsync(BuildPrompt(url, schema), cancellationToken: cancellationToken).ConfigureAwait(false);

        return submission.Value
            ?? throw new ExtractionFailedException(
                $"The agent did not submit a valid {typeof(T).Name}. Last response: {response.Text}",
                submission.LastError);
    }

    internal static JsonElement CreateSchema<T>() =>
        AIJsonUtilities.CreateJsonSchema(typeof(T), serializerOptions: JsonOptions);

    internal static string BuildPrompt(Uri url, JsonElement schema) =>
        $"Open {url} and extract the following fields from the page. JSON Schema of the result:\n{schema.GetRawText()}";

    internal sealed class Submission<T>
        where T : class
    {
        public T? Value { get; private set; }

        public string? LastError { get; private set; }

        public string Accept(string json)
        {
            if (Value is not null)
            {
                return $"rejected: a result was already accepted. Do not call {SubmitToolName} again.";
            }

            try
            {
                Value = JsonSerializer.Deserialize<T>(json, JsonOptions)
                    ?? throw new JsonException("The submission was empty.");
                LastError = null;
                return "accepted";
            }
            catch (JsonException exception)
            {
                LastError = exception.Message;
                return $"rejected: {exception.Message} Call {SubmitToolName} again with corrected arguments.";
            }
        }
    }
}
