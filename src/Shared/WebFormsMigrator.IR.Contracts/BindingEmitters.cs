using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace WebFormsMigrator.IR.Contracts;

public enum TargetFramework { React, Angular, JQuery }

/// <summary>Text may be empty when the expression could not be translated; Warnings then say why.</summary>
public sealed record EmitResult(string Text, IReadOnlyList<string> Warnings);

public abstract class ExpressionEmitter
{
    protected const int Atom = 10;
    protected const int UnaryPrec = 8;
    protected static readonly Regex Ident = new(@"^[A-Za-z_$][A-Za-z0-9_$]*$", RegexOptions.Compiled);

    public abstract TargetFramework Target { get; }
    public virtual string ItemName { get; set; } = "row";
    public virtual string IndexName { get; set; } = "index";

    // ----- per-framework wrappers -----
    public abstract string Content(string js);                       // inline text: {x} | {{ x }} | ${x}
    public abstract string Attribute(string aspName, string js);     // CssClass, NavigateUrl, Enabled ...
    public abstract string Command(string commandName, string argJs);// CommandName + CommandArgument
    public abstract string TwoWay(string field);                     // Bind("Field")
    public abstract string Todo(string raw);                         // placeholder for untranslatable text
    protected abstract (string Text, int Prec) RenderFormat(
        (string Text, int Prec) value, FormatSpec spec, string rawFormat, List<string> warnings);

    // ----- public entry points -----
    public EmitResult EmitContent(BindingResult r)
    {
        if (!r.IsSupported) return new EmitResult(Todo(r.Raw), r.Diagnostics);
        var w = new List<string>();
        return new EmitResult(Content(Render(r.Tree!, w).Text), w);
    }

    public string EmitRawJs(Expr e)
    {
        var w = new List<string>();
        return Render(e, w).Text;
    }

    /// <summary>Attribute context. For Text/Value with Bind(...) emits two-way binding.</summary>
    public EmitResult EmitAttribute(string aspName, BindingResult r)
    {
        if (!r.IsSupported) return Unresolved(r);
        if (r.IsTwoWay && r.Tree is FieldExpr f &&
            (aspName.Equals("Text", StringComparison.OrdinalIgnoreCase) ||
             aspName.Equals("Value", StringComparison.OrdinalIgnoreCase)))
            return new EmitResult(TwoWay(f.Name), Array.Empty<string>());

        var w = new List<string>();
        return new EmitResult(Attribute(aspName, Render(r.Tree!, w).Text), w);
    }

    /// <summary>CommandName="Edit" CommandArgument='&lt;%# Eval("ActorId") %&gt;' -> a wired handler call.</summary>
    public EmitResult EmitCommand(string commandName, BindingResult commandArgument)
    {
        if (!commandArgument.IsSupported) return Unresolved(commandArgument);
        var w = new List<string>();
        return new EmitResult(Command(commandName, Render(commandArgument.Tree!, w).Text), w);
    }

    private static EmitResult Unresolved(BindingResult r) =>
        new("", new[] { $"TODO manual: cannot translate '{r.Raw}'" }.Concat(r.Diagnostics).ToList());

    // ----- rendering with precedence-aware parentheses -----
    public virtual (string Text, int Prec) Render(Expr e, List<string> w)
    {
        switch (e)
        {
            case ItemExpr: return (ItemName, Atom);
            case IndexExpr: return (IndexName, Atom);
            case FieldExpr fe: return (Field(fe.Name), Atom);
            case MemberExpr me: return (Member(me.Name), Atom);
            case ViewStateExpr vs: return RenderViewState(vs.Key, w);
            case ServerStateExpr ss: return RenderServerState(ss, w);
            case LiteralExpr le: return (le.Js, Atom);
            case ConvertExpr ce: return ($"{ce.To}({Render(ce.Value, w).Text})", Atom);
            case FormatExpr fx: return RenderFormat(Render(fx.Value, w), NetFormat.Parse(fx.NetFormat), fx.NetFormat, w);
            case BinaryExpr be:
            {
                int p = BinaryPrec(be.Op);
                var left = Render(be.Left, w);
                var right = Render(be.Right, w);
                return ($"{Wrap(left, p)} {be.Op} {Wrap(right, p + 1)}", p);
            }
            case UnaryExpr ue:
                return ($"{ue.Op}{Wrap(Render(ue.Operand, w), UnaryPrec)}", UnaryPrec);
            case ConditionalExpr co:
            {
                var cond = Render(co.Condition, w);
                var yes = Render(co.WhenTrue, w);
                var no = Render(co.WhenFalse, w);
                return ($"{Wrap(cond, 1)} ? {Wrap(yes, 0)} : {Wrap(no, 0)}", 0);
            }
            case CallExpr ca:
                return ($"{ca.Name}({string.Join(", ", ca.Args.Select(a => Wrap(Render(a, w), 0)))})", Atom);
            case MethodCallExpr mc:
                return ($"{Wrap(Render(mc.Target, w), Atom)}.{mc.Name}({string.Join(", ", mc.Args.Select(a => Wrap(Render(a, w), 0)))})", Atom);
            default:
                throw new InvalidOperationException($"Unhandled node {e.GetType().Name}");
        }
    }

    /// <summary>Set by a generator that owns the component's ViewState state: returns the target expression that reads
    /// <c>ViewState["Key"]</c> (a ViewState-backed property, or the per-component <c>viewState</c> object). Without one,
    /// the read can't be tied to declared state, so it degrades to the safe fallback instead of an undeclared name.</summary>
    public Func<string, string>? ViewStateResolver { get; set; }

    /// <summary>Set by a generator that maps Session/Application/Cache to a state store: (store, key) → the target expression
    /// (e.g. <c>sessionValues['Key']</c>). Without one the read degrades to the safe fallback, never an undeclared name.</summary>
    public Func<string, string, string>? ServerStateResolver { get; set; }

    private (string Text, int Prec) RenderServerState(ServerStateExpr e, List<string> w)
    {
        if (ServerStateResolver is not null) return (ServerStateResolver(e.Store, e.Key), Atom);
        w.Add($"{e.Store}[\"{e.Key}\"] is not tied to a state store here; emitted as a safe fallback.");
        return ($"/* {e.Store}[{BindingExpressionParser.JsString(e.Key)}] not resolvable here */ (false as any)", Atom);
    }

    private (string Text, int Prec) RenderViewState(string key, List<string> w)
    {
        if (ViewStateResolver is not null) return (ViewStateResolver(key), Atom);
        w.Add($"ViewState[\"{key}\"] is not tied to component state here; emitted as a safe fallback.");
        return ($"/* ViewState[{BindingExpressionParser.JsString(key)}] not resolvable here */ (false as any)", Atom);
    }

    protected static string Wrap((string Text, int Prec) r, int minPrec) =>
        r.Prec < minPrec ? $"({r.Text})" : r.Text;

    private static int BinaryPrec(string op) => op switch
    {
        "??" => 1,
        "||" => 2,
        "&&" => 3,
        "==" or "!=" or "===" or "!==" => 4,
        "<" or ">" or "<=" or ">=" => 5,
        "+" or "-" => 6,
        _ => 7, // * / %
    };

    protected virtual string Field(string name)
    {
        var camel = LowerFirst(name);
        return Ident.IsMatch(camel)
            ? $"(({ItemName} as any)?.{camel} ?? '')"
            : $"(({ItemName} as any)?.[{BindingExpressionParser.JsString(name)}] ?? '')";
    }

    protected virtual string Member(string name)
    {
        var camel = LowerFirst(name);
        return Ident.IsMatch(camel)
            ? $"((row as any)?.{camel} ?? (row as any)?.{name} ?? (props as any)?.{camel} ?? (props as any)?.{name} ?? '')"
            : $"((row as any)?.[{BindingExpressionParser.JsString(name)}] ?? '')";
    }

    public static string LowerFirst(string s) => s.Length == 0 ? s : char.ToLowerInvariant(s[0]) + s.Substring(1);

    protected static string SafeComment(string raw) => raw.Replace("*/", "* /").Replace("--", "- -");

    // names shared by all three emitters
    protected static string? SpecialAttribute(string aspName) => aspName.ToLowerInvariant() switch
    {
        "cssclass" => "class",
        "navigateurl" => "href",
        "imageurl" => "src",
        "tooltip" => "title",
        _ => null,
    };
    protected static bool IsNegatedBoolean(string aspName, out string htmlName)
    {
        switch (aspName.ToLowerInvariant())
        {
            case "enabled": htmlName = "disabled"; return true;
            case "visible": htmlName = "hidden"; return true;
            default: htmlName = ""; return false;
        }
    }
}

// React and jQuery share plain-JS helpers (formatDate, formatCurrency, ...).
public abstract class JsEmitterBase : ExpressionEmitter
{
    protected override (string Text, int Prec) RenderFormat(
        (string Text, int Prec) value, FormatSpec spec, string rawFormat, List<string> warnings)
    {
        string v = Wrap(value, 0);
        switch (spec.Kind)
        {
            case FormatKind.Date:
                return ($"formatDate({v}, {BindingExpressionParser.JsString(spec.Pattern)})", Atom);
            case FormatKind.Currency: return ($"formatCurrency({v})", Atom);
            case FormatKind.Number: return ($"formatNumber({v}, {spec.Decimals})", Atom);
            case FormatKind.Percent: return ($"formatPercent({v}, {spec.Decimals})", Atom);
            default:
                warnings.Add($"Format '{rawFormat}' not recognized; value emitted unformatted");
                return value;
        }
    }
}

public sealed class ReactEmitter : JsEmitterBase
{
    public override TargetFramework Target => TargetFramework.React;

    public override string Content(string js) => "{" + js + "}";

    public override string Attribute(string aspName, string js)
    {
        if (IsNegatedBoolean(aspName, out var flag)) return $"{flag}={{!({js})}}";
        string name = SpecialAttribute(aspName) switch
        {
            "class" => "className",
            { } other => other,
            null => LowerFirst(aspName),
        };
        return $"{name}={{{js}}}";
    }

    public override string Command(string commandName, string argJs) =>
        $"onClick={{() => handle{commandName}({argJs})}}";

    public override string TwoWay(string field)
    {
        var camel = LowerFirst(field);
        return $"value={{({ItemName} as any)?.{camel} ?? ''}} onChange={{e => setItem({{ ...{ItemName}, {camel}: e.target.value }})}}";
    }

    public override string Todo(string raw) => "{/* TODO: manual translation needed: " + SafeComment(raw) + " */}";
}

public sealed class AngularEmitter : ExpressionEmitter
{
    public override TargetFramework Target => TargetFramework.Angular;
    public override string IndexName => "i";

    public override string Content(string js) => "{{ " + js + " }}";

    public override string Attribute(string aspName, string js)
    {
        if (IsNegatedBoolean(aspName, out var flag)) return $"[{flag}]=\"!({js})\"";
        string name = SpecialAttribute(aspName) ?? LowerFirst(aspName);
        return $"[{name}]=\"{js}\"";
    }

    public override string Command(string commandName, string argJs) =>
        $"(click)=\"on{commandName}({argJs})\"";

    public override string TwoWay(string field) => $"[(ngModel)]=\"{ItemName}.{LowerFirst(field)}\"";

    public override string Todo(string raw) => "<!-- TODO: manual translation needed: " + SafeComment(raw) + " -->";

    protected override string Field(string name) => $"{ItemName}.{LowerFirst(name)}";
    protected override string Member(string name) => LowerFirst(name);

    // Angular templates cannot call globals (Number(), String(), new Date()), so use operators instead.
    public override (string Text, int Prec) Render(Expr e, List<string> w)
    {
        switch (e)
        {
            case ConvertExpr c:
            {
                var inner = Render(c.Value, w);
                return c.To switch
                {
                    "Number" => ($"+{Wrap(inner, UnaryPrec)}", UnaryPrec),
                    "Boolean" => ($"!!{Wrap(inner, UnaryPrec)}", UnaryPrec),
                    _ => ($"'' + {Wrap(inner, 7)}", 6),
                };
            }
            case LiteralExpr { Js: "new Date()" }:
            case CallExpr { Name: "new Date" }:
                w.Add("Angular templates cannot construct Date objects; expose a component member instead.");
                break;
        }
        return base.Render(e, w);
    }

    protected override (string Text, int Prec) RenderFormat(
        (string Text, int Prec) value, FormatSpec spec, string rawFormat, List<string> warnings)
    {
        string v = Wrap(value, 0);
        switch (spec.Kind)
        {
            case FormatKind.Date:
                return ($"{v} | date:{BindingExpressionParser.JsString(spec.Pattern.Replace("tt", "a"))}", -1);
            case FormatKind.Currency: return ($"{v} | currency", -1);
            case FormatKind.Number:
                return ($"{v} | number:'1.{spec.Decimals}-{spec.Decimals}'", -1);
            case FormatKind.Percent:
                return ($"{v} | percent:'1.{spec.Decimals}-{spec.Decimals}'", -1);
            default:
                warnings.Add($"Format '{rawFormat}' not recognized; value emitted unformatted");
                return value;
        }
    }
}

public sealed class JQueryEmitter : JsEmitterBase
{
    public override TargetFramework Target => TargetFramework.JQuery;

    // Output is for ES6 template literals: `<td>${...}</td>`
    public override string Content(string js) => "${" + js + "}";

    public override string Attribute(string aspName, string js)
    {
        if (IsNegatedBoolean(aspName, out var flag)) return $"${{({js}) ? '' : '{flag}'}}";
        string name = SpecialAttribute(aspName) ?? LowerFirst(aspName);
        return $"{name}=\"${{{js}}}\"";
    }

    // pair with one delegated handler: $(document).on('click','[data-command]', ...)
    public override string Command(string commandName, string argJs) =>
        $"data-command=\"{commandName}\" data-command-argument=\"${{{argJs}}}\"";

    public override string TwoWay(string field) =>
        $"value=\"${{{ItemName}.{LowerFirst(field)}}}\" data-field=\"{field}\"";

    public override string Todo(string raw) => "<!-- TODO: manual translation needed: " + SafeComment(raw) + " -->";

    protected override string Field(string name) => $"{ItemName}.{LowerFirst(name)}";
    protected override string Member(string name) => LowerFirst(name);
}

// ---------- Facade ----------
public static class BindingTranspiler
{
    public static ExpressionEmitter CreateEmitter(TargetFramework target) => target switch
    {
        TargetFramework.React => new ReactEmitter(),
        TargetFramework.Angular => new AngularEmitter(),
        TargetFramework.JQuery => new JQueryEmitter(),
        _ => throw new ArgumentOutOfRangeException(nameof(target)),
    };

    /// <summary>Translate one scanned &lt;% %&gt; block used as inline content.</summary>
    public static EmitResult TranspileBlock(MarkupBlock block, BindingExpressionParser parser, ExpressionEmitter emitter)
    {
        switch (block.Kind)
        {
            case BlockKind.DataBinding:
            case BlockKind.Output:
            case BlockKind.EncodedOutput:
                return emitter.EmitContent(parser.Parse(block.Inner));

            case BlockKind.Comment:
            case BlockKind.Directive:
                return new EmitResult("", Array.Empty<string>());

            case BlockKind.ExpressionBuilder:
                return new EmitResult(emitter.Todo(block.Raw),
                    new[] { "<%$ %> expression builders (resources / appSettings) need a config or i18n mapping" });

            default:
                return new EmitResult(emitter.Todo(block.Raw),
                    new[] { "Server-side code block (scriptlet) cannot be auto-translated" });
        }
    }
}

/// <summary>Ship this once per generated React / jQuery app (e.g. src/wf-format.ts).</summary>
public static class FormatHelpers
{
    public const string TypeScript = """
export function formatDate(value: unknown, pattern: string): string {
  if (value == null || value === '') return '';
  const d = value instanceof Date ? value : new Date(value as string);
  if (isNaN(d.getTime())) return String(value);
  const pad = (n: number, w = 2) => String(n).padStart(w, '0');
  const h12 = d.getHours() % 12 || 12;
  const tokens: Record<string, string> = {
    yyyy: String(d.getFullYear()), yy: pad(d.getFullYear() % 100),
    MMMM: d.toLocaleString('en-US', { month: 'long' }),
    MMM: d.toLocaleString('en-US', { month: 'short' }),
    MM: pad(d.getMonth() + 1), M: String(d.getMonth() + 1),
    dd: pad(d.getDate()), d: String(d.getDate()),
    HH: pad(d.getHours()), hh: pad(h12),
    mm: pad(d.getMinutes()), ss: pad(d.getSeconds()),
    tt: d.getHours() < 12 ? 'AM' : 'PM',
  };
  return pattern.replace(/yyyy|yy|MMMM|MMM|MM|M|dd|d|HH|hh|mm|ss|tt/g, t => tokens[t]);
}

export function formatCurrency(v: unknown): string {
  const n = Number(v);
  return isNaN(n) ? String(v ?? '') : n.toLocaleString('en-US', { style: 'currency', currency: 'USD' });
}

export function formatNumber(v: unknown, decimals = 2): string {
  const n = Number(v);
  return isNaN(n) ? String(v ?? '') :
    n.toLocaleString('en-US', { minimumFractionDigits: decimals, maximumFractionDigits: decimals });
}

export function formatPercent(v: unknown, decimals = 2): string {
  const n = Number(v);
  return isNaN(n) ? String(v ?? '') :
    n.toLocaleString('en-US', { style: 'percent', minimumFractionDigits: decimals, maximumFractionDigits: decimals });
}
""";
}
