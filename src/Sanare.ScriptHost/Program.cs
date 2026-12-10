using System.Text.Json;
using Sanare.ScriptHost;

// The first line is the request; the application keeps standard input open to answer the script's HTTP calls on later lines.
var requestLine = await Console.In.ReadLineAsync().ConfigureAwait(false)
    ?? throw new InvalidOperationException("No script request was sent on standard input.");
var request = JsonSerializer.Deserialize<ScriptRequest>(requestLine)
    ?? throw new InvalidOperationException("No script request was sent on standard input.");

var response = await ScriptSession.RunAsync(request, new StdioHttpGate(Console.In, Console.Out)).ConfigureAwait(false);
await Console.Out.WriteLineAsync(ScriptProtocol.ResultMarker + JsonSerializer.Serialize(response)).ConfigureAwait(false);
await Console.Out.FlushAsync().ConfigureAwait(false);

// A timed-out script that ignores its token keeps a thread busy; ending the process is what actually stops it.
Environment.Exit(0);
