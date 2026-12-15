using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Sanare.ScriptHost;

/// <summary>
/// Refuses extraction scripts that reach outside the page. Scripts are written by a model while it reads untrusted
/// page content, so a hostile page could otherwise steer one into file, process, network or reflection calls that then
/// run in-process on every later extraction.
/// </summary>
/// <remarks>
/// Every type a script names, constructs or calls into must come from an allowed namespace, or be one of a few safe
/// types in <c>System</c>. <c>dynamic</c>, unsafe code and <c>#r</c>/<c>#load</c> are refused. This is a compile-time
/// allow-list, not a sandbox: scripts still run with the host's permissions.
/// </remarks>
internal static class ScriptGuard
{
    private static readonly HashSet<string> AllowedNamespaces = new(StringComparer.Ordinal)
    {
        "Microsoft.Playwright",
        "Sanare.ScriptHost",
        "System.Collections.Generic",
        "System.Globalization",
        "System.Linq",
        "System.Text",
        "System.Text.Json",
        "System.Text.Json.Nodes",
        "System.Text.RegularExpressions",
        "System.Threading.Tasks",
    };

    private static readonly HashSet<string> AllowedTypes = new(StringComparer.Ordinal)
    {
        "System.Action", "System.Array", "System.Boolean", "System.Byte", "System.Char", "System.Convert",
        "System.DateOnly", "System.DateTime", "System.DateTimeKind", "System.DateTimeOffset", "System.DayOfWeek",
        "System.Decimal", "System.Double", "System.Enum", "System.Exception", "System.FormatException",
        "System.FormattableString", "System.Func", "System.Guid", "System.IAsyncDisposable", "System.IComparable",
        "System.IDisposable", "System.IEquatable", "System.IFormatProvider", "System.Index", "System.Int16",
        "System.Int32", "System.Int64", "System.InvalidOperationException", "System.Math", "System.MathF",
        "System.MemoryExtensions", "System.MidpointRounding", "System.Nullable", "System.Object",
        "System.OperationCanceledException", "System.Range", "System.ReadOnlySpan", "System.SByte", "System.Single",
        "System.Span", "System.String", "System.StringComparer", "System.StringComparison", "System.StringSplitOptions",
        "System.TimeOnly", "System.TimeSpan", "System.TimeoutException", "System.Tuple", "System.UInt16",
        "System.UInt32", "System.UInt64", "System.Uri", "System.UriKind", "System.ValueTuple", "System.ValueType",
        "System.Void", "System.Threading.CancellationToken", "System.Runtime.CompilerServices.IsExternalInit",
    };

    // Playwright types that can launch processes, open other contexts, make requests from the host or write files.
    private static readonly HashSet<string> DeniedPlaywrightTypes = new(StringComparer.Ordinal)
    {
        "Playwright", "IPlaywright", "ICDPSession", "IVideo", "IDownload", "IFileChooser",
    };

    private static readonly string[] DeniedPlaywrightTypePrefixes =
        ["Browser", "IBrowser", "APIRequest", "IAPIRequest", "APIResponse", "IAPIResponse", "Tracing", "ITracing"];

    // Members that read or write host files, or reach the browser, context or request APIs from a page.
    private static readonly HashSet<string> DeniedPlaywrightMembers = new(StringComparer.Ordinal)
    {
        "Context", "Browser", "APIRequest", "Tracing", "Video", "SetInputFilesAsync", "SetInputFiles",
        "RouteFromHARAsync", "RouteFromHAR", "SaveAsAsync", "ExposeBindingAsync", "ExposeFunctionAsync",
    };

    // A page route takes precedence over the fixture's context route and its ContinueAsync goes to the network.
    private static readonly HashSet<string> OfflineDeniedMembers = new(StringComparer.Ordinal)
    {
        "RouteAsync", "RouteWebSocketAsync", "UnrouteAsync", "UnrouteAllAsync",
    };

    /// <summary>Returns why <paramref name="compilation"/> is refused, empty when it only touches allowed APIs.</summary>
    /// <param name="compilation">The compiled script.</param>
    /// <param name="offline">Whether the script runs on a fixture, where page-level routing is refused as well.</param>
    public static IReadOnlyList<string> Check(Compilation compilation, bool offline = false)
    {
        var problems = new List<string>();
        foreach (var tree in compilation.SyntaxTrees)
        {
            var model = compilation.GetSemanticModel(tree);
            var root = tree.GetRoot();

            foreach (var directive in root.DescendantTrivia().Select(trivia => trivia.GetStructure()).OfType<DirectiveTriviaSyntax>())
            {
                if (directive is ReferenceDirectiveTriviaSyntax or LoadDirectiveTriviaSyntax)
                {
                    problems.Add(Describe(directive, $"'{directive.ToString().Trim()}' is not allowed."));
                }
            }

            foreach (var node in root.DescendantNodes())
            {
                if (Problem(node, model, offline) is { } problem)
                {
                    problems.Add(problem);
                }
            }
        }

        return [.. problems.Distinct(StringComparer.Ordinal)];
    }

    private static string? Problem(SyntaxNode node, SemanticModel model, bool offline)
    {
        if (node is UnsafeStatementSyntax or FixedStatementSyntax or PointerTypeSyntax or FunctionPointerTypeSyntax)
        {
            return Describe(node, "unsafe code is not allowed.");
        }

        if (node is not (SimpleNameSyntax or ObjectCreationExpressionSyntax or ImplicitObjectCreationExpressionSyntax))
        {
            return null;
        }

        if (model.GetTypeInfo(node).Type is { TypeKind: TypeKind.Dynamic })
        {
            return Describe(node, "'dynamic' is not allowed.");
        }

        if (model.GetSymbolInfo(node).Symbol is not { } symbol)
        {
            return null;
        }

        if (TypeOf(symbol) is { } type && !IsAllowed(type))
        {
            return Describe(node, $"'{type.ToDisplayString()}' is not allowed in extraction scripts.");
        }

        return IsDeniedMember(symbol, offline) ? Describe(node, $"'{symbol.ToDisplayString()}' is not allowed in extraction scripts.") : null;
    }

    private static bool IsDeniedMember(ISymbol symbol, bool offline) =>
        IsDeniedPlaywrightMember(symbol) || (offline && IsOfflineDeniedMember(symbol));

    private static ITypeSymbol? TypeOf(ISymbol symbol) => symbol switch
    {
        INamespaceSymbol or ILocalSymbol or IParameterSymbol or IRangeVariableSymbol or ILabelSymbol or IDiscardSymbol => null,
        IMethodSymbol { ReducedFrom: { } extension } => extension.ContainingType,
        ITypeSymbol type => type,
        _ => symbol.ContainingType,
    };

    internal static bool IsAllowed(ITypeSymbol type)
    {
        switch (type)
        {
            case IArrayTypeSymbol array:
                return IsAllowed(array.ElementType);
            case ITypeParameterSymbol or IErrorTypeSymbol:
                return true;
            case { TypeKind: TypeKind.Dynamic or TypeKind.Pointer or TypeKind.FunctionPointer }:
                return false;
        }

        if (type is INamedTypeSymbol { IsGenericType: true } generic && !generic.TypeArguments.All(IsAllowed))
        {
            return false;
        }

        var outermost = type;
        while (outermost.ContainingType is { } containing)
        {
            outermost = containing;
        }

        // The script's own declarations (local functions, the submission class) are compiled from source.
        if (outermost.Locations.Any(location => location.IsInSource))
        {
            return true;
        }

        var ns = outermost.ContainingNamespace?.ToDisplayString() ?? "";
        if (ns == PlaywrightNamespace && IsDeniedPlaywrightType(outermost.Name))
        {
            return false;
        }

        return AllowedNamespaces.Contains(ns) || AllowedTypes.Contains($"{ns}.{outermost.Name}");
    }

    private const string PlaywrightNamespace = "Microsoft.Playwright";

    private static bool IsDeniedPlaywrightType(string name) =>
        DeniedPlaywrightTypes.Contains(name) || DeniedPlaywrightTypePrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal));

    private static bool IsDeniedPlaywrightMember(ISymbol symbol)
    {
        if (symbol.ContainingType?.ContainingNamespace?.ToDisplayString() != PlaywrightNamespace || symbol is ITypeSymbol)
        {
            return false;
        }

        return DeniedPlaywrightMembers.Contains(symbol.Name) || symbol.Name.Contains("Path", StringComparison.Ordinal);
    }

    private static bool IsOfflineDeniedMember(ISymbol symbol) =>
        symbol.ContainingType?.ContainingNamespace?.ToDisplayString() == PlaywrightNamespace && symbol is not ITypeSymbol && OfflineDeniedMembers.Contains(symbol.Name);

    private static string Describe(SyntaxNode node, string problem)
    {
        var position = node.GetLocation().GetLineSpan().StartLinePosition;
        return $"({position.Line + 1},{position.Character + 1}): {problem}";
    }
}
