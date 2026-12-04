using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using Microsoft.Playwright;

namespace Sanare.ScriptHost;

/// <summary>Compiles extraction scripts against <see cref="ScriptGlobals"/> and refuses the ones <see cref="ScriptGuard"/> rejects.</summary>
internal static class ScriptCompiler
{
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

    /// <summary>Returns the compiler errors, or the APIs the script may not use; empty when it is ready to run.</summary>
    public static IReadOnlyList<string> Compile(string script) => Prepare(script, out _);

    /// <summary>Compiles and guards the script once, returning the errors (empty when it is ready to run) and the compiled script.</summary>
    public static IReadOnlyList<string> Prepare(string script, out Script<string> prepared)
    {
        prepared = CSharpScript.Create<string>(script, Options, typeof(ScriptGlobals));
        var errors = prepared.Compile()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Select(diagnostic => diagnostic.ToString())
            .ToList();
        return errors.Count > 0 ? errors : ScriptGuard.Check(prepared.GetCompilation());
    }
}
