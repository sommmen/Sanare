using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Sanare.Core.Extraction;

/// <summary>
/// A host tool whose parameter schema is given as JSON Schema rather than inferred from a delegate, so the schema the
/// model sees is exactly the contract the host checks. <paramref name="handle"/> receives the call's arguments as JSON
/// and returns the text the model reads back.
/// </summary>
internal sealed class HostTool(
    string name,
    string description,
    JsonElement schema,
    Func<JsonElement, CancellationToken, Task<string>> handle) : AIFunction
{
    public override string Name => name;

    public override string Description => description;

    public override JsonElement JsonSchema => schema;

    protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken) =>
        await handle(JsonSerializer.SerializeToElement(arguments.ToDictionary(pair => pair.Key, pair => pair.Value)), cancellationToken)
            .ConfigureAwait(false);
}
