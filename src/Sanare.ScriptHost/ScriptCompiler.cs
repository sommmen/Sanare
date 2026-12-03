using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using Microsoft.Playwright;

namespace Sanare.ScriptHost;

/// <summary>Compiles extraction scripts against <see cref="ScriptGlobals"/> and refuses the ones <see cref="ScriptGuard"/> rejects.</summary>
internal static class ScriptCompiler
{
    private const int MaxCachedScripts = 64;

    private static readonly ScriptOptions Options = ScriptOptions.Default
        .AddReferences(typeof(IPage).Assembly, typeof(JsonSerializer).Assembly, typeof(Enumerable).Assembly)
        .AddImports(
            "System",
            "System.Collections.Generic",
            "System.Globalization",
            "System.Linq",
            "System.Text.Json",
            "System.Text.RegularExpressions",
            "System.Threading.Tasks",
            "Microsoft.Playwright");

    private static readonly ConcurrentDictionary<string, Script<string>> Compiled = new(StringComparer.Ordinal);

    /// <summary>Returns the compiler errors, or the APIs the script may not use; empty when it is ready to run.</summary>
    public static IReadOnlyList<string> Compile(string script)
    {
        var prepared = Prepare(script);
        var errors = prepared.Compile()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Select(diagnostic => diagnostic.ToString())
            .ToList();
        return errors.Count > 0 ? errors : ScriptGuard.Check(prepared.GetCompilation());
    }

    public static Script<string> Prepare(string script)
    {
        if (Compiled.TryGetValue(script, out var cached))
        {
            return cached;
        }

        var compiled = CSharpScript.Create<string>(script, Options, typeof(ScriptGlobals));
        if (compiled.Compile().Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            || ScriptGuard.Check(compiled.GetCompilation()).Count > 0)
        {
            return compiled;
        }

        // Only working, permitted scripts are cached, and the cache is bounded so a long-running host that keeps
        // re-authoring scripts does not hold every old compilation forever.
        if (Compiled.Count >= MaxCachedScripts)
        {
            Compiled.Clear();
        }

        return Compiled.GetOrAdd(script, compiled);
    }
}
