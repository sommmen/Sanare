using System.Text.Json;
using Sanare.ScriptHost;

var request = JsonSerializer.Deserialize<ScriptRequest>(await Console.In.ReadToEndAsync().ConfigureAwait(false))
    ?? throw new InvalidOperationException("No script request was sent on standard input.");

var response = await ScriptSession.RunAsync(request).ConfigureAwait(false);
await Console.Out.WriteLineAsync(ScriptProtocol.ResultMarker + JsonSerializer.Serialize(response)).ConfigureAwait(false);
await Console.Out.FlushAsync().ConfigureAwait(false);

// A timed-out script that ignores its token keeps a thread busy; ending the process is what actually stops it.
Environment.Exit(0);
