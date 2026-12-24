using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Migrator.Transpiler;

/// <summary>What a host answers for a node: text for an expression, lines for a statement, or a decision that it cannot / need not be translated.</summary>
public sealed class HostResult
{
    internal enum Kind { Expression, Lines, Drop, Fail }

    internal Kind Type { get; private init; }
    internal string Text { get; private init; } = "";
    internal IReadOnlyList<string> Lines { get; private init; } = Array.Empty<string>();
    internal bool WireToRealApi { get; private init; }

    /// <summary>The TypeScript text of an expression (the host takes care of parentheses it needs).</summary>
    public static HostResult Expression(string text) => new() { Type = Kind.Expression, Text = text };

    /// <summary>The lines of a statement, verbatim (comments such as `// BYPASSED` included).</summary>
    public static HostResult Statement(IEnumerable<string> lines) => new() { Type = Kind.Lines, Lines = lines.ToList() };

    /// <summary>No browser equivalent and nothing to keep: the statement is dropped with a comment.</summary>
    public static HostResult Drop(string reason) => new() { Type = Kind.Drop, Text = reason };

    /// <summary>Cannot be translated: the statement stays a commented original + TODO.</summary>
    public static HostResult Untranslatable(string reason, bool wireToRealApi = false) => new() { Type = Kind.Fail, Text = reason, WireToRealApi = wireToRealApi };
}

/// <summary>Services the transpiler offers a host while it decides about a node.</summary>
public interface IHostServices
{
    SemanticModel Model { get; }

    /// <summary>The TypeScript of a sub-expression, translated by the transpiler (the host is asked about it first).</summary>
    string Translate(ExpressionSyntax expression);

    /// <summary>Arguments in parameter order (named, optional, ref/out handled) as TypeScript texts.</summary>
    IReadOnlyList<string> Arguments(ArgumentListSyntax arguments, IMethodSymbol? method);
}

/// <summary>
/// Optional extension point for code whose names mean something the C# alone does not say (for instance a page whose controls are
/// not declared in the source). Every method returns null to leave the node to the transpiler. Standalone use needs no host.
/// </summary>
public interface ITranspileHost
{
    /// <summary>A whole statement (bypass, logging, no-ops). Asked before the statement is lowered.</summary>
    HostResult? Statement(StatementSyntax statement, IHostServices services) => null;

    /// <summary>A simple name (`txtName`, `total`); <paramref name="symbol"/> is null when the name is not declared in the input.</summary>
    HostResult? Name(IdentifierNameSyntax name, ISymbol? symbol, IHostServices services) => null;

    HostResult? MemberAccess(MemberAccessExpressionSyntax access, IHostServices services) => null;

    HostResult? Invocation(InvocationExpressionSyntax invocation, IHostServices services) => null;

    HostResult? Assignment(AssignmentExpressionSyntax assignment, IHostServices services) => null;

    HostResult? Creation(ExpressionSyntax creation, IHostServices services) => null;
}
