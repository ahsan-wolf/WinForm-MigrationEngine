using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace WebFormsMigrator.IR.Contracts;

// ---------- Neutral expression tree (framework independent) ----------
public abstract record Expr;
public sealed record ItemExpr : Expr;                                            // Container.DataItem
public sealed record IndexExpr : Expr;                                           // Container.ItemIndex
public sealed record FieldExpr(string Name) : Expr;                              // Eval("Name") / Bind("Name") / XPath("Name")
public sealed record MemberExpr(string Name) : Expr;                             // code-behind member
public sealed record ServerStateExpr(string Store, string Key) : Expr;                  // Session/Application/Cache["Key"] (statekit-backed)
public sealed record ViewStateExpr(string Key) : Expr;                           // ViewState["Key"] (component-local state)
public sealed record LiteralExpr(string Js) : Expr;                              // already JS-formatted literal
public sealed record ConvertExpr(string To, Expr Value) : Expr;                  // Number | String | Boolean
public sealed record FormatExpr(Expr Value, string NetFormat) : Expr;            // "{0:MM/dd/yyyy}"
public sealed record BinaryExpr(string Op, Expr Left, Expr Right) : Expr;
public sealed record UnaryExpr(string Op, Expr Operand) : Expr;
public sealed record ConditionalExpr(Expr Condition, Expr WhenTrue, Expr WhenFalse) : Expr;
public sealed record CallExpr(string Name, IReadOnlyList<Expr> Args) : Expr;     // method call
public sealed record MethodCallExpr(Expr Target, string Name, IReadOnlyList<Expr> Args) : Expr; // JS string method

/// <summary>Tree == null means "could not translate"; Raw is always preserved for the IR.</summary>
public sealed record BindingResult(string Raw, Expr? Tree, bool IsTwoWay, IReadOnlyList<string> Diagnostics)
{
    public bool IsSupported => Tree != null;
}

// ---------- .NET format-string classification ----------
public enum FormatKind { Date, Currency, Number, Percent, Unknown }
public sealed record FormatSpec(FormatKind Kind, string Pattern, int Decimals);

public static class NetFormat
{
    private static readonly Regex Wrapper = new(@"^\{\s*0\s*(?::(?<spec>.*))?\}$", RegexOptions.Singleline);

    public static FormatSpec Parse(string format)
    {
        string spec = format.Trim();
        var m = Wrapper.Match(spec);
        if (m.Success) spec = m.Groups["spec"].Success ? m.Groups["spec"].Value : "";
        if (spec.Length == 0) return new FormatSpec(FormatKind.Unknown, "", 0);

        char head = spec[0];
        string rest = spec.Substring(1);
        bool standard = rest.Length == 0 || rest.All(char.IsDigit);

        if (standard)
        {
            int dec = rest.Length == 0 ? -1 : int.Parse(rest, CultureInfo.InvariantCulture);
            if (head == 'd' && rest.Length == 0) return new FormatSpec(FormatKind.Date, "M/d/yyyy", 0);
            if (head == 'D' && rest.Length == 0) return new FormatSpec(FormatKind.Date, "MMMM d, yyyy", 0);
            if (head == 'C' || head == 'c') return new FormatSpec(FormatKind.Currency, "", dec < 0 ? 2 : dec);
            if (head is 'N' or 'n' or 'F' or 'f') return new FormatSpec(FormatKind.Number, "", dec < 0 ? 2 : dec);
            if (head == 'P' || head == 'p') return new FormatSpec(FormatKind.Percent, "", dec < 0 ? 2 : dec);
        }

        // custom date pattern, e.g. MM/dd/yyyy hh:mm tt
        if (spec.IndexOfAny(new[] { 'y', 'M', 'd', 'H', 'h', 's' }) >= 0)
            return new FormatSpec(FormatKind.Date, spec, 0);

        return new FormatSpec(FormatKind.Unknown, spec, 0);
    }
}

// ---------- Parser ----------
public sealed class BindingExpressionParser
{
    private sealed class UnsupportedException : Exception
    {
        public UnsupportedException(string message) : base(message) { }
    }

    private static readonly Regex FormatItem = new(@"\{(\d+)(?::([^}]*))?\}", RegexOptions.Compiled);
    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);

    private static readonly Dictionary<string, string> ZeroArgStringMethods = new()
    {
        ["Trim"] = "trim",
        ["ToUpper"] = "toUpperCase",
        ["ToLower"] = "toLowerCase",
        ["ToUpperInvariant"] = "toUpperCase",
        ["ToLowerInvariant"] = "toLowerCase",
    };

    private static readonly Dictionary<string, string> OneArgStringMethods = new()
    {
        ["Contains"] = "includes",
        ["StartsWith"] = "startsWith",
        ["EndsWith"] = "endsWith",
    };

    private readonly HashSet<string> _members;

    /// <param name="knownMembers">Names of code-behind members (from MemberIr) that expressions may reference.</param>
    public BindingExpressionParser(IEnumerable<string>? knownMembers = null)
    {
        _members = new HashSet<string>(knownMembers ?? Array.Empty<string>(), StringComparer.Ordinal);
    }

    /// <param name="expression">Text between &lt;%# and %&gt; (e.g. <c>Eval("Name")</c>).</param>
    public BindingResult Parse(string expression)
    {
        string text = expression.Trim();
        if (text.Length == 0) return Fail(expression, "Empty expression");

        // Clean any leading/trailing ASP.NET delimiters or comments if passed
        if (text.StartsWith("<%#", StringComparison.Ordinal) || text.StartsWith("<%=", StringComparison.Ordinal) || text.StartsWith("<%:", StringComparison.Ordinal))
        {
            text = text.Substring(3);
        }
        else if (text.StartsWith("<%", StringComparison.Ordinal))
        {
            text = text.Substring(2);
        }
        if (text.EndsWith("%>", StringComparison.Ordinal))
        {
            text = text.Substring(0, text.Length - 2);
        }
        text = text.Trim();
        if (text.Contains('&'))
        {
            text = System.Net.WebUtility.HtmlDecode(text);
        }

        ExpressionSyntax syntax = SyntaxFactory.ParseExpression(text);
        if (syntax.ContainsDiagnostics) return Fail(expression, "Not a valid C# expression");

        try
        {
            bool twoWay = syntax is InvocationExpressionSyntax inv
                          && inv.Expression is IdentifierNameSyntax id
                          && id.Identifier.Text == "Bind";
            return new BindingResult(expression, Visit(syntax), twoWay, Array.Empty<string>());
        }
        catch (UnsupportedException ex)
        {
            return Fail(expression, ex.Message);
        }
    }

    private static BindingResult Fail(string raw, string reason) =>
        new(raw, null, false, new[] { reason });

    // ----- visitors -----
    private Expr Visit(ExpressionSyntax n)
    {
        switch (n)
        {
            case ParenthesizedExpressionSyntax paren: return Visit(paren.Expression);
            case LiteralExpressionSyntax lit: return VisitLiteral(lit);
            case IdentifierNameSyntax id: return VisitIdentifier(id.Identifier.Text);
            case MemberAccessExpressionSyntax ma: return VisitMemberAccess(ma);
            case InvocationExpressionSyntax inv: return VisitInvocation(inv);
            case CastExpressionSyntax cast: return VisitCast(cast);
            case ElementAccessExpressionSyntax ea: return VisitElementAccess(ea);
            case BinaryExpressionSyntax bin: return VisitBinary(bin);
            case PrefixUnaryExpressionSyntax un: return VisitUnary(un);
            case ConditionalExpressionSyntax cond:
                return new ConditionalExpr(Visit(cond.Condition), Visit(cond.WhenTrue), Visit(cond.WhenFalse));
            default:
                throw new UnsupportedException($"Unsupported C# construct: {n.Kind()}");
        }
    }

    private static Expr VisitLiteral(LiteralExpressionSyntax l)
    {
        switch (l.Kind())
        {
            case SyntaxKind.StringLiteralExpression:
            case SyntaxKind.CharacterLiteralExpression:
                return new LiteralExpr(JsString(l.Token.ValueText));
            case SyntaxKind.NumericLiteralExpression:
                return new LiteralExpr(System.Convert.ToString(l.Token.Value, CultureInfo.InvariantCulture) ?? "0");
            case SyntaxKind.TrueLiteralExpression: return new LiteralExpr("true");
            case SyntaxKind.FalseLiteralExpression: return new LiteralExpr("false");
            case SyntaxKind.NullLiteralExpression: return new LiteralExpr("null");
            default: throw new UnsupportedException($"Unsupported literal: {l.Kind()}");
        }
    }

    private Expr VisitIdentifier(string name)
    {
        if (_members.Contains(name)) return new MemberExpr(name);
        // If not in members but valid identifier, treat as component member/field
        return new MemberExpr(name);
    }

    private Expr VisitMemberAccess(MemberAccessExpressionSyntax m)
    {
        string text = Whitespace.Replace(m.ToString(), "");
        switch (text)
        {
            case "Container.DataItem": return new ItemExpr();
            case "Container.ItemIndex":
            case "Container.DataItemIndex": return new IndexExpr();
            case "string.Empty":
            case "String.Empty": return new LiteralExpr("''");
            case "DBNull.Value": return new LiteralExpr("null");
            case "DateTime.Now":
            case "DateTime.Today": return new LiteralExpr("new Date()");
        }

        if (m.Expression is ThisExpressionSyntax) return VisitIdentifier(m.Name.Identifier.Text);
        throw new UnsupportedException($"Unsupported member access: {text}");
    }

    /// <summary>Only <c>ViewState["Key"]</c> (also <c>this.ViewState</c> / <c>Page.ViewState</c>) is component-scoped and
    /// mappable; Session/Application/Cache and non-literal keys stay unsupported so they degrade to a review comment.</summary>
    private static Expr VisitElementAccess(ElementAccessExpressionSyntax ea)
    {
        var isViewState = ea.Expression is IdentifierNameSyntax { Identifier.Text: "ViewState" }
                          || ea.Expression is MemberAccessExpressionSyntax { Name.Identifier.Text: "ViewState" };
        if (isViewState && ea.ArgumentList.Arguments.Count == 1
            && ea.ArgumentList.Arguments[0].Expression is LiteralExpressionSyntax { RawKind: (int)SyntaxKind.StringLiteralExpression } key)
        {
            return new ViewStateExpr(key.Token.ValueText);
        }
        var sharedStore = ea.Expression switch
        {
            IdentifierNameSyntax id => id.Identifier.Text,
            MemberAccessExpressionSyntax ma => ma.Name.Identifier.Text,
            _ => null
        };
        if (sharedStore is "Session" or "Application" or "Cache" && ea.ArgumentList.Arguments.Count == 1
            && ea.ArgumentList.Arguments[0].Expression is LiteralExpressionSyntax { RawKind: (int)SyntaxKind.StringLiteralExpression } skey)
        {
            return new ServerStateExpr(sharedStore, skey.Token.ValueText);
        }
        throw new UnsupportedException($"Unsupported indexer access: {ea}");
    }

    private Expr VisitInvocation(InvocationExpressionSyntax inv)
    {
        var args = inv.ArgumentList.Arguments.Select(a => a.Expression).ToList();
        string callee = Whitespace.Replace(inv.Expression.ToString(), "");

        // Eval / Bind / DataBinder.Eval
        if (callee is "Eval" or "Bind") return VisitEval(args, 0, callee);
        if (callee == "DataBinder.Eval")
        {
            if (args.Count >= 2 && Whitespace.Replace(args[0].ToString(), "") == "Container.DataItem")
                return VisitEval(args, 1, callee);
            throw new UnsupportedException("DataBinder.Eval is only supported with Container.DataItem");
        }

        // ResolveUrl / ResolveClientUrl support: ResolveUrl("~/js/lib.js") -> '/js/lib.js'
        if (callee is "ResolveUrl" or "ResolveClientUrl" or "Page.ResolveUrl")
        {
            if (args.Count >= 1 && IsStringLiteral(args[0]))
            {
                var rawUrl = ((LiteralExpressionSyntax)args[0]).Token.ValueText.Trim();
                var resolved = rawUrl.StartsWith("~/") ? rawUrl[1..] : rawUrl;
                return new LiteralExpr(JsString(resolved));
            }
        }

        // XPath support: XPath("./@admin") or XPath("price")
        if (callee is "XPath")
        {
            if (args.Count >= 1 && IsStringLiteral(args[0]))
            {
                var rawPath = ((LiteralExpressionSyntax)args[0]).Token.ValueText.Trim();
                var fieldName = rawPath.TrimStart('.', '/').TrimStart('@');
                return new FieldExpr(fieldName);
            }
            throw new UnsupportedException("XPath() needs a literal XPath expression");
        }

        // Convert.ToXxx(x)
        if (callee.StartsWith("Convert.To", StringComparison.Ordinal) && args.Count == 1)
        {
            switch (callee)
            {
                case "Convert.ToString": return new ConvertExpr("String", Visit(args[0]));
                case "Convert.ToInt16":
                case "Convert.ToInt32":
                case "Convert.ToInt64":
                case "Convert.ToDouble":
                case "Convert.ToDecimal":
                case "Convert.ToSingle": return new ConvertExpr("Number", Visit(args[0]));
                case "Convert.ToBoolean": return new ConvertExpr("Boolean", Visit(args[0]));
                case "Convert.ToDateTime": return new CallExpr("new Date", new[] { Visit(args[0]) });
            }
        }

        // string.Format / IsNullOrEmpty
        if (callee is "string.Format" or "String.Format")
        {
            if (args.Count >= 2 && IsStringLiteral(args[0]))
                return BuildFormat(((LiteralExpressionSyntax)args[0]).Token.ValueText, args.Skip(1).Select(Visit).ToList());
            throw new UnsupportedException("string.Format needs a literal format string");
        }
        if (callee is "string.IsNullOrEmpty" or "String.IsNullOrEmpty" && args.Count == 1)
            return new UnaryExpr("!", Visit(args[0]));
        if (callee is "string.IsNullOrWhiteSpace" or "String.IsNullOrWhiteSpace" && args.Count == 1)
        {
            var v = Visit(args[0]);
            return new BinaryExpr("||",
                new UnaryExpr("!", v),
                new UnaryExpr("!", new MethodCallExpr(new ConvertExpr("String", v), "trim", Array.Empty<Expr>())));
        }

        // instance calls: x.ToString("d"), x.Trim() ...
        if (inv.Expression is MemberAccessExpressionSyntax ma)
        {
            string method = ma.Name.Identifier.Text;

            if (ma.Expression is ThisExpressionSyntax)
            {
                return new CallExpr(method, args.Select(Visit).ToList());
            }

            Expr target = Visit(ma.Expression);
            if (method == "ToString" && args.Count == 0) return new ConvertExpr("String", target);
            if (method == "ToString" && args.Count == 1 && IsStringLiteral(args[0]))
                return new FormatExpr(target, "{0:" + ((LiteralExpressionSyntax)args[0]).Token.ValueText + "}");
            if (args.Count == 0 && ZeroArgStringMethods.TryGetValue(method, out var zero))
                return new MethodCallExpr(target, zero, Array.Empty<Expr>());
            if (args.Count == 1 && OneArgStringMethods.TryGetValue(method, out var one))
                return new MethodCallExpr(target, one, new[] { Visit(args[0]) });

            throw new UnsupportedException($"Unsupported method call: {method}()");
        }

        // plain code-behind method or helper: GetStatus(Eval("X")), FormatName(...)
        if (inv.Expression is IdentifierNameSyntax idName)
        {
            return new CallExpr(idName.Identifier.Text, args.Select(Visit).ToList());
        }

        throw new UnsupportedException($"Unsupported call: {callee}");
    }

    private static Expr VisitEval(List<ExpressionSyntax> args, int offset, string callee)
    {
        int n = args.Count - offset;
        if (n < 1 || n > 2 || !IsStringLiteral(args[offset]))
            throw new UnsupportedException($"{callee}() needs a literal field name");

        var field = new FieldExpr(((LiteralExpressionSyntax)args[offset]).Token.ValueText);
        if (n == 1) return field;

        if (!IsStringLiteral(args[offset + 1]))
            throw new UnsupportedException($"{callee}() format string must be a literal");
        var fmt = ((LiteralExpressionSyntax)args[offset + 1]).Token.ValueText;
        return BuildFormat(fmt, new List<Expr> { field });
    }

    private static Expr BuildFormat(string fmt, List<Expr> values)
    {
        var parts = new List<Expr>();
        int pos = 0;
        foreach (Match m in FormatItem.Matches(fmt))
        {
            if (m.Index > pos) parts.Add(new LiteralExpr(JsString(fmt.Substring(pos, m.Index - pos))));
            int idx = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            if (idx >= values.Count) throw new UnsupportedException("string.Format placeholder index out of range");
            parts.Add(m.Groups[2].Success ? new FormatExpr(values[idx], "{0:" + m.Groups[2].Value + "}") : values[idx]);
            pos = m.Index + m.Length;
        }
        if (pos < fmt.Length) parts.Add(new LiteralExpr(JsString(fmt.Substring(pos))));
        if (parts.Count == 0) parts.Add(new LiteralExpr("''"));

        Expr acc = parts[0];
        if (acc is not LiteralExpr) acc = new BinaryExpr("+", new LiteralExpr("''"), acc); // force string concat
        for (int i = 1; i < parts.Count; i++) acc = new BinaryExpr("+", acc, parts[i]);
        return acc;
    }

    private Expr VisitCast(CastExpressionSyntax c)
    {
        string type = c.Type.ToString().Replace("?", "").Trim();
        Expr inner = Visit(c.Expression);
        switch (type)
        {
            case "int": case "long": case "short": case "byte":
            case "double": case "float": case "decimal":
            case "Int32": case "Int64": case "Double": case "Decimal":
                return new ConvertExpr("Number", inner);
            default:
                return inner; // (bool), (string), (object), (DateTime) ... : JS is dynamic, drop the cast
        }
    }

    private Expr VisitBinary(BinaryExpressionSyntax b)
    {
        string? op = b.Kind() switch
        {
            SyntaxKind.AddExpression => "+",
            SyntaxKind.SubtractExpression => "-",
            SyntaxKind.MultiplyExpression => "*",
            SyntaxKind.DivideExpression => "/",
            SyntaxKind.ModuloExpression => "%",
            SyntaxKind.EqualsExpression => "===",
            SyntaxKind.NotEqualsExpression => "!==",
            SyntaxKind.LogicalAndExpression => "&&",
            SyntaxKind.LogicalOrExpression => "||",
            SyntaxKind.LessThanExpression => "<",
            SyntaxKind.GreaterThanExpression => ">",
            SyntaxKind.LessThanOrEqualExpression => "<=",
            SyntaxKind.GreaterThanOrEqualExpression => ">=",
            SyntaxKind.CoalesceExpression => "??",
            _ => null
        };
        if (op == null) throw new UnsupportedException($"Unsupported operator: {b.OperatorToken.Text}");

        Expr left = Visit(b.Left), right = Visit(b.Right);

        // x == null must also match undefined in JS
        if ((op == "===" || op == "!==") && (IsNull(left) || IsNull(right)))
            op = op == "===" ? "==" : "!=";

        return new BinaryExpr(op, left, right);
    }

    private Expr VisitUnary(PrefixUnaryExpressionSyntax u)
    {
        string? op = u.Kind() switch
        {
            SyntaxKind.LogicalNotExpression => "!",
            SyntaxKind.UnaryMinusExpression => "-",
            SyntaxKind.UnaryPlusExpression => "+",
            _ => null
        };
        if (op == null) throw new UnsupportedException($"Unsupported unary operator: {u.OperatorToken.Text}");
        return new UnaryExpr(op, Visit(u.Operand));
    }

    private static bool IsNull(Expr e) => e is LiteralExpr { Js: "null" };

    private static bool IsStringLiteral(ExpressionSyntax e) =>
        e is LiteralExpressionSyntax l && l.IsKind(SyntaxKind.StringLiteralExpression);

    public static string JsString(string s) =>
        "'" + s.Replace("\\", "\\\\").Replace("'", "\\'").Replace("\r", "").Replace("\n", "\\n") + "'";
}
