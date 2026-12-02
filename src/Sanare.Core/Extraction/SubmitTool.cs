using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Sanare.Core.Extraction;

/// <summary>
/// A host tool whose parameter schema is given as JSON Schema rather than inferred from a delegate, so the schema the
/// model sees is exactly the contract the result is deserialized against. <paramref name="accept"/> receives the call's
/// arguments as JSON and returns the text the model reads back: an acknowledgement, or why the result was refused.
/// </summary>
internal sealed class SubmitTool(string name, string description, JsonElement schema, Func<string, string> accept) : AIFunction
{
    public override string Name => name;

    public override string Description => description;

    public override JsonElement JsonSchema => schema;

    protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(arguments.ToDictionary(pair => pair.Key, pair => pair.Value));
        return ValueTask.FromResult<object?>(accept(json));
    }
}
