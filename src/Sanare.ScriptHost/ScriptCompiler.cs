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

    /// <summary>Returns whether the script reads the <see cref="ScriptGlobals"/> member <paramref name="global"/>, not a local or parameter of that name.</summary>
    public static bool ReadsGlobal(string script, string global)
    {
        var compilation = CSharpScript.Create<string>(script, Options, typeof(ScriptGlobals)).GetCompilation();
        foreach (var tree in compilation.SyntaxTrees)
        {
            var model = compilation.GetSemanticModel(tree);
            foreach (var name in tree.GetRoot().DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.IdentifierNameSyntax>())
            {
                if (name.Identifier.ValueText == global
                    && model.GetSymbolInfo(name).Symbol is IPropertySymbol { ContainingType.Name: nameof(ScriptGlobals) })
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Compiles and guards the script once, returning the errors (empty when it is ready to run) and the compiled script.</summary>
    /// <param name="script">The script source.</param>
    /// <param name="prepared">The compiled script.</param>
    /// <param name="offline">Whether the script will run on a fixture, which additionally refuses the page-level routing a script could use to reach past the fixture's interception.</param>
    public static IReadOnlyList<string> Prepare(string script, out Script<string> prepared, bool offline = false)
    {
        prepared = CSharpScript.Create<string>(script, Options, typeof(ScriptGlobals));
        var errors = prepared.Compile()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Select(diagnostic => diagnostic.ToString())
            .ToList();
        return errors.Count > 0 ? errors : ScriptGuard.Check(prepared.GetCompilation(), offline);
    }
}
